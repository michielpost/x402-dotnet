using Moq;
using Solnet.Programs;
using Solnet.Rpc;
using Solnet.Rpc.Builders;
using Solnet.Rpc.Core.Http;
using Solnet.Rpc.Messages;
using Solnet.Rpc.Models;
using Solnet.Rpc.Types;
using Solnet.Wallet;
using Solnet.Wallet.Bip39;
using x402.Core.Enums;
using x402.Core.Models.Facilitator;
using x402.Core.Models.v2;

namespace x402.Facilitator.Solana.Tests
{
    /// <summary>
    /// Settlement behaviour of SolanaPaymentService after the transaction is submitted. Submitting only
    /// means the node accepted the transaction; settlement succeeds once its signature is confirmed. A
    /// transaction that fails on chain, or whose blockhash expires before it lands, is not a successful
    /// settlement; one that is still unconfirmed while its blockhash is valid is settlement_pending
    /// with its signature (x402 v2 §9), as on the EVM path.
    /// </summary>
    [TestFixture]
    public class SolanaSettlementConfirmationTests
    {
        private const string Network = "solana-devnet";
        private const string Blockhash = "5Tx8F3jgSHx21CbtjwmdaKPLM5tWmreWAnPrbqHomSJF";
        private const string Signature = "5VERv8NMvzbJMEkV8xnrLkEaWRtSz9CosKDYjCJjBRnbJLgp8uirBgmQpjKhoR4tjF3ZpRzrFmBV6UjKdiSZkQUW";

        /// <summary>Keeps the status poll short so the timeout paths run without waiting.</summary>
        private sealed class FastSolanaPaymentService : SolanaPaymentService
        {
            public FastSolanaPaymentService(IRpcClient rpcClient, Wallet facilitatorSigner) : base(rpcClient, facilitatorSigner) { }
            protected override int MaxStatusAttempts => 3;
            protected override int StatusPollDelayMs => 0;
        }

        private static RequestResult<T> Ok<T>(T value) => new()
        {
            WasHttpRequestSuccessful = true,
            WasRequestSuccessfullyHandled = true,
            Result = value
        };

        private static RequestResult<ResponseValue<List<SignatureStatusInfo>>> Status(SignatureStatusInfo? info) =>
            Ok(new ResponseValue<List<SignatureStatusInfo>> { Value = new List<SignatureStatusInfo> { info! } });

        private static (PaymentPayloadHeader Payload, PaymentRequirements Requirements, Wallet Facilitator) BuildPayment()
        {
            var facilitator = new Wallet(WordCount.Twelve, WordList.English);
            var client = new Wallet(WordCount.Twelve, WordList.English);
            var transaction = new TransactionBuilder()
                .SetRecentBlockHash(Blockhash)
                .SetFeePayer(facilitator.Account.PublicKey)
                .AddInstruction(MemoProgram.NewMemo(client.Account.PublicKey, "x402 test"))
                .Build(new List<Account> { client.Account, facilitator.Account });

            var requirements = new PaymentRequirements
            {
                Scheme = PaymentScheme.Exact,
                Network = Network,
                Amount = "1000",
                Asset = "4zMMC9srt5Ri5X14GAgXhaHii3GnPAEERYPJgZJDncDU",
                PayTo = client.Account.PublicKey.Key
            };
            var payload = new PaymentPayloadHeader
            {
                X402Version = 2,
                Accepted = new PaymentRequirements
                {
                    Scheme = PaymentScheme.Exact,
                    Network = Network,
                    Amount = "1000",
                    Asset = requirements.Asset,
                    PayTo = requirements.PayTo
                },
                Payload = new Payload
                {
                    Signature = Convert.ToBase64String(transaction),
                    Authorization = new Authorization { From = client.Account.PublicKey.Key }
                }
            };
            return (payload, requirements, facilitator);
        }

        /// <summary>An RPC client whose simulation passes and whose submit returns <paramref name="submit"/>.</summary>
        private static Mock<IRpcClient> Rpc(RequestResult<string> submit)
        {
            var rpc = new Mock<IRpcClient>();
            rpc.Setup(r => r.SimulateTransactionAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Commitment>(), It.IsAny<bool>(), It.IsAny<IList<string>>()))
                .ReturnsAsync(Ok(new ResponseValue<SimulationLogs> { Value = new SimulationLogs() }));
            rpc.Setup(r => r.SendTransactionAsync(It.IsAny<byte[]>(), It.IsAny<bool>(), It.IsAny<Commitment>()))
                .ReturnsAsync(submit);
            return rpc;
        }

        private static SettlementResponse Settle(Mock<IRpcClient> rpc, PaymentPayloadHeader payload, PaymentRequirements requirements, Wallet facilitator)
            => new FastSolanaPaymentService(rpc.Object, facilitator).SettlePayment(payload, requirements).GetAwaiter().GetResult();

        [Test]
        public void Confirmed_signature_settles_with_the_signature()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.SetupSequence(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(new SignatureStatusInfo { ConfirmationStatus = "confirmed" }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.True);
            Assert.That(response.Transaction, Is.EqualTo(Signature));
            rpc.Verify(r => r.SendTransactionAsync(It.IsAny<byte[]>(), It.IsAny<bool>(), It.IsAny<Commitment>()), Times.Once);
        }

        [Test]
        public void Onchain_error_is_invalid_transaction_state_with_the_signature()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.Setup(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true))
                .ReturnsAsync(Status(new SignatureStatusInfo { ConfirmationStatus = "confirmed", Error = new TransactionError() }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.InvalidTransactionState));
            Assert.That(response.Transaction, Is.EqualTo(Signature));
        }

        [Test]
        public void Unconfirmed_at_timeout_with_a_valid_blockhash_is_pending_with_the_signature()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.Setup(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true)).ReturnsAsync(Status(null));
            rpc.Setup(r => r.IsBlockHashValidAsync(Blockhash, It.IsAny<Commitment>())).ReturnsAsync(Ok(new ResponseValue<bool> { Value = true }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.SettlementPending));
            Assert.That(response.Transaction, Is.EqualTo(Signature));
        }

        [Test]
        public void Not_found_after_the_blockhash_expired_is_terminal_with_no_transaction()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.Setup(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true)).ReturnsAsync(Status(null));
            rpc.Setup(r => r.IsBlockHashValidAsync(Blockhash, It.IsAny<Commitment>())).ReturnsAsync(Ok(new ResponseValue<bool> { Value = false }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.InvalidTransactionState));
            Assert.That(response.Transaction, Is.Empty);
        }

        [Test]
        public void Processed_status_after_blockhash_expiry_is_pending_with_the_signature()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.SetupSequence(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(new SignatureStatusInfo { ConfirmationStatus = "processed" }));
            rpc.Setup(r => r.IsBlockHashValidAsync(Blockhash, It.IsAny<Commitment>())).ReturnsAsync(Ok(new ResponseValue<bool> { Value = false }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.SettlementPending));
            Assert.That(response.Transaction, Is.EqualTo(Signature));
        }

        [Test]
        public void Status_read_failure_after_blockhash_expiry_is_pending_with_the_signature()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(Ok(Signature));
            rpc.SetupSequence(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), true))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(Status(null))
                .ReturnsAsync(new RequestResult<ResponseValue<List<SignatureStatusInfo>>>
                {
                    WasHttpRequestSuccessful = true,
                    WasRequestSuccessfullyHandled = false,
                    Reason = "rpc unavailable"
                });
            rpc.Setup(r => r.IsBlockHashValidAsync(Blockhash, It.IsAny<Commitment>())).ReturnsAsync(Ok(new ResponseValue<bool> { Value = false }));

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.SettlementPending));
            Assert.That(response.Transaction, Is.EqualTo(Signature));
        }

        [Test]
        public void Submit_rejected_by_the_node_reports_a_spec_code_not_the_raw_message()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(new RequestResult<string>
            {
                WasHttpRequestSuccessful = true,
                WasRequestSuccessfullyHandled = false,
                Reason = "Transaction simulation failed: Blockhash not found"
            });

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.InvalidTransactionState));
            Assert.That(response.Transaction, Is.Empty);
            rpc.Verify(r => r.GetSignatureStatusesAsync(It.IsAny<List<string>>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Submit_transport_failure_is_unexpected_settle_error()
        {
            var (payload, requirements, facilitator) = BuildPayment();
            var rpc = Rpc(new RequestResult<string> { WasHttpRequestSuccessful = false, Reason = "connection refused" });

            var response = Settle(rpc, payload, requirements, facilitator);

            Assert.That(response.Success, Is.False);
            Assert.That(response.ErrorReason, Is.EqualTo(FacilitatorErrorCodes.UnexpectedSettleError));
            Assert.That(response.Transaction, Is.Empty);
        }
    }
}
