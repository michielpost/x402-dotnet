using x402.Core;

namespace x402.Core.Tests
{
    [TestFixture]
    public class PaymentAmountFormatterTests
    {
        [TestCase("1000000", 6, "1")]
        [TestCase("1500000", 6, "1.5")]
        [TestCase("123", 6, "0.000123")]
        public void Format_SixDecimalAsset_ReturnsTokenAmount(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [TestCase("1000000000000000000000000000000", 30, "1")]
        [TestCase("2500000000000000000000000000000", 30, "2.5")]
        [TestCase("1000000000000000000000000", 30, "0.000001")] // 10^24 raw
        [TestCase("123456789000000000000000000000000", 30, "123.456789")]
        [TestCase("10000000000000000", 30, "0")] // Fits in System.Decimal; 10^30 does not.
        public void Format_ThirtyDecimalAsset_ReturnsTokenAmount(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [TestCase("10000000000000000000000000000", 28, "1")] // Largest scale the decimal path handles.
        [TestCase("100000000000000000000000000000", 29, "1")] // One more decimal switches to BigInteger.
        public void Format_DecimalScaleBoundary_ReturnsTokenAmount(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [TestCase("500000000000000000000000", 30, "0.000001")] // Half rounds up.
        [TestCase("499999999999999999999999", 30, "0")]
        [TestCase("1", 30, "0")]
        public void Format_RoundsToSixPlaces_AwayFromZero(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [TestCase("-2500000000000000000000000000000", 30, "-2.5")]
        [TestCase("-500000000000000000000000", 30, "-0.000001")]
        [TestCase("-1", 30, "0")]
        public void Format_NegativeAmount_UsesSignOfRoundedValue(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [TestCase("100000000000000000000000000000", 6, "100000000000000000000000")]
        [TestCase("100,000,000,000,000,000,000,000,000,000", 6, "100000000000000000000000")]
        public void Format_AmountAboveDecimalRange_ReturnsFullValue(string amount, int decimals, string expected)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.EqualTo(expected));
        }

        [Test]
        public void Format_LongDecimalString_IsReadWhenDecimalsFitInSystemDecimal()
        {
            var amount = "0." + new string('0', 90) + "1";

            Assert.That(PaymentAmountFormatter.Format(amount, 6), Is.EqualTo("0"));
        }

        [TestCase("abc", 6)]
        [TestCase("", 30)]
        [TestCase(null, 30)]
        [TestCase("1000000", -1)]
        public void Format_UnreadableInput_ReturnsNull(string? amount, int decimals)
        {
            Assert.That(PaymentAmountFormatter.Format(amount, decimals), Is.Null);
        }

        [Test]
        public void Format_AmountTextLongerThanEightyCharacters_ReturnsNull()
        {
            var amount = new string('9', 81);

            Assert.That(PaymentAmountFormatter.Format(amount, 30), Is.Null);
        }
    }
}
