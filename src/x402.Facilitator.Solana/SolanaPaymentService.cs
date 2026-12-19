using Solnet.Rpc;
using Solnet.Rpc.Models;
using Solnet.Rpc.Types;
using Solnet.Wallet;
using x402.Core.Enums;
using x402.Core.Models.Facilitator;
using x402.Core.Models.v2;

namespace x402.Facilitator.Solana;

public class SolanaPaymentService : IPaymentService
{
    // Solnet RPC client
    private readonly IRpcClient _rpcClient;

    // Facilitator's Keypair (from Solnet.Wallet)
    private readonly Wallet _facilitatorSigner;

    public SolanaPaymentService(IRpcClient rpcClient, Wallet facilitatorSigner)
    {
        _rpcClient = rpcClient;
        _facilitatorSigner = facilitatorSigner;
    }

    /// <summary>Maximum number of signature status polls after the transaction is submitted. Overridable for tests.</summary>
    protected virtual int MaxStatusAttempts => 30;

    /// <summary>Delay in milliseconds between signature status polls. Overridable for tests.</summary>
    protected virtual int StatusPollDelayMs => 1000;

    private void VerifySchemesAndNetworks(PaymentPayloadHeader payload, PaymentRequirements requirements)
    {
        if (payload.Accepted.Scheme != PaymentScheme.Exact || requirements.Scheme != PaymentScheme.Exact)
            throw new ArgumentException(FacilitatorErrorCodes.UnsupportedScheme);

        if (payload.Accepted.Network != requirements.Network)
            throw new ArgumentException(FacilitatorErrorCodes.InvalidNetwork);

        if (requirements.Network is not ("solana" or "solana-devnet" or "solana-testnet" or "solana-mainnet-beta"))
            throw new ArgumentException(FacilitatorErrorCodes.InvalidNetwork);
    }

    public async Task<VerificationResponse> VerifyPayment(
        PaymentPayloadHeader payload,
        PaymentRequirements requirements)
    {
        var payer = payload.ExtractPayerFromPayload();

        try
        {
            VerifySchemesAndNetworks(payload, requirements);

            // For Solana, payload.Payload.Signature contains base64-encoded transaction
            var transactionBase64 = payload.Payload.Signature;

            // Simulate the transaction - pass base64 string directly
            var simulationResult = await _rpcClient.SimulateTransactionAsync(
                transactionBase64,
                commitment: Commitment.Confirmed,
                sigVerify: true // Must verify the client's signature
            );

            // Check for error in the simulation response
            // Solnet returns errors in the Error property  
            if (simulationResult.WasRequestSuccessfullyHandled == false ||
                simulationResult.Result?.Value?.Error != null)
            {
                throw new Exception(FacilitatorErrorCodes.SimulationFailed);
            }

            return new VerificationResponse
            {
                IsValid = true,
                Payer = payer
            };
        }
        catch (ArgumentException e) when (e.Message.StartsWith("unsupported") || e.Message.StartsWith("invalid"))
        {
            return new VerificationResponse
            {
                IsValid = false,
                InvalidReason = e.Message,
                Payer = payer
            };
        }
        catch (Exception e)
        {
            Console.WriteLine($"Unexpected verify error: {e.Message}");
            var invalidReason = e.Message.Contains(FacilitatorErrorCodes.SimulationFailed)
                ? FacilitatorErrorCodes.SimulationFailed
                : FacilitatorErrorCodes.UnexpectedError;

            return new VerificationResponse
            {
                IsValid = false,
                InvalidReason = invalidReason,
                Payer = payer
            };
        }
    }

    public async Task<SettlementResponse> SettlePayment(
        PaymentPayloadHeader payload,
        PaymentRequirements requirements)
    {
        var verifyResponse = await VerifyPayment(payload, requirements);

        if (!verifyResponse.IsValid)
        {
            return new SettlementResponse
            {
                Success = false,
                ErrorReason = verifyResponse.InvalidReason,
                Network = payload.Accepted.Network,
                Transaction = "",
                Payer = verifyResponse.Payer
            };
        }

        var transactionBytes = Convert.FromBase64String(payload.Payload.Signature);
        var transaction = Transaction.Deserialize(transactionBytes);

        // 1. Get the facilitator's signature (for the fee payer)
        var messageData = transaction.CompileMessage();
        var facilitatorSignature = _facilitatorSigner.Account.Sign(messageData);

        // 2. Get the client's existing signature (must be the second signature)
        var clientSignature = transaction.Signatures[0];

        // 3. Rebuild signatures: [Facilitator Signature, Client Signature]
        // The facilitator MUST be the first signature (index 0)
        transaction.Signatures = new List<SignaturePubKeyPair>
        {
            new SignaturePubKeyPair { Signature = facilitatorSignature, PublicKey = _facilitatorSigner.Account.PublicKey },
            clientSignature
        };

        var payer = verifyResponse.Payer;

        // 4. Submit. The commitment passed here is the preflight commitment: the call returns once the
        // node accepts the transaction, not once it is confirmed.
        var serializedTransaction = transaction.Serialize();
        var result = await _rpcClient.SendTransactionAsync(
            serializedTransaction,
            commitment: Commitment.Confirmed
        );

        if (!result.WasSuccessful || string.IsNullOrEmpty(result.Result))
        {
            // Nothing was broadcast. Keep the node's message for the logs; report a spec code.
            Console.WriteLine($"Solana submit failed: {result.Reason}");
            return new SettlementResponse
            {
                Success = false,
                ErrorReason = result.WasHttpRequestSuccessful
                    ? FacilitatorErrorCodes.InvalidTransactionState
                    : FacilitatorErrorCodes.UnexpectedSettleError,
                Network = payload.Accepted.Network,
                Transaction = "",
                Payer = payer
            };
        }

        // 5. Confirm: poll the signature status until it is confirmed, fails, or the poll runs out.
        var signature = result.Result;
        for (var attempt = 0; attempt < MaxStatusAttempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(StatusPollDelayMs);

            var outcome = await GetSignatureOutcomeAsync(signature);
            if (outcome == SignatureOutcome.Confirmed)
                return Settled(payload, signature, payer);
            if (outcome == SignatureOutcome.Failed)
                return NotSettled(payload, FacilitatorErrorCodes.InvalidTransactionState, signature, payer);
        }

        // 6. Not confirmed in time. If the blockhash has expired the transaction can no longer land:
        // check the status once more. A definitive not-found is terminal with no transaction; a
        // still-processed outcome or a failed status read proves nothing, so both stay pending with
        // the signature. Otherwise (blockhash still valid, or its state unknown) the transaction may
        // still land: report settlement_pending with the signature so the payer can reconcile
        // instead of paying again.
        if (await IsBlockhashExpiredAsync(transaction.RecentBlockHash))
        {
            var last = await GetSignatureOutcomeAsync(signature);
            if (last == SignatureOutcome.Confirmed)
                return Settled(payload, signature, payer);
            if (last == SignatureOutcome.Failed)
                return NotSettled(payload, FacilitatorErrorCodes.InvalidTransactionState, signature, payer);
            if (last == SignatureOutcome.NotFound)
                return NotSettled(payload, FacilitatorErrorCodes.InvalidTransactionState, "", payer);
            return NotSettled(payload, FacilitatorErrorCodes.SettlementPending, signature, payer);
        }

        return NotSettled(payload, FacilitatorErrorCodes.SettlementPending, signature, payer);
    }

    private enum SignatureOutcome
    {
        NotFound,
        Pending,
        Confirmed,
        Failed,
        ReadFailed
    }

    private async Task<SignatureOutcome> GetSignatureOutcomeAsync(string signature)
    {
        try
        {
            var status = await _rpcClient.GetSignatureStatusesAsync(new List<string> { signature }, true);
            if (!status.WasSuccessful)
                return SignatureOutcome.ReadFailed;
            var info = status.Result?.Value?.FirstOrDefault();
            if (info == null)
                return SignatureOutcome.NotFound;
            if (info.Error != null)
                return SignatureOutcome.Failed;
            return info.ConfirmationStatus is "confirmed" or "finalized"
                ? SignatureOutcome.Confirmed
                : SignatureOutcome.Pending;
        }
        catch (Exception e)
        {
            // A failed status read says nothing about the transaction: callers keep polling, and the
            // expiry check reports pending rather than a false terminal failure.
            Console.WriteLine($"Solana signature status read failed: {e.Message}");
            return SignatureOutcome.ReadFailed;
        }
    }

    private async Task<bool> IsBlockhashExpiredAsync(string blockhash)
    {
        try
        {
            var valid = await _rpcClient.IsBlockHashValidAsync(blockhash, Commitment.Confirmed);
            return valid.WasSuccessful && valid.Result?.Value == false;
        }
        catch (Exception e)
        {
            // Unknown: treat as possibly still valid, so the answer is pending, never a false terminal failure.
            Console.WriteLine($"Solana blockhash validity read failed: {e.Message}");
            return false;
        }
    }

    private static SettlementResponse Settled(PaymentPayloadHeader payload, string signature, string? payer) => new()
    {
        Success = true,
        ErrorReason = null,
        Network = payload.Accepted.Network,
        Transaction = signature,
        Payer = payer
    };

    private static SettlementResponse NotSettled(PaymentPayloadHeader payload, string errorReason, string transaction, string? payer) => new()
    {
        Success = false,
        ErrorReason = errorReason,
        Network = payload.Accepted.Network,
        Transaction = transaction,
        Payer = payer
    };
}