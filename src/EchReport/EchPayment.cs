using System;

namespace IbkrToEtax
{
    public class EchPayment
    {
        public DateTime PaymentDate { get; set; }
        public DateTime? ExDate { get; set; }
        public string? Name { get; set; }
        public decimal Quantity { get; set; }
        /// <summary>Gross amount in <see cref="Currency"/>, while the gross revenues are always in CHF.</summary>
        public decimal Amount { get; set; }
        public string Currency { get; set; } = "CHF";
        /// <summary>Rate used to convert the amount to CHF, or null if the amount was not converted from its original currency.</summary>
        public decimal? ExchangeRate { get; set; }
        public decimal GrossRevenueA { get; set; }
        public decimal GrossRevenueB { get; set; }
        public decimal WithHoldingTaxClaim { get; set; }
        public decimal AdditionalWithHoldingTaxUSA { get; set; }
    }
}
