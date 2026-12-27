using System.Xml.Linq;

namespace IbkrToEtax.IbkrReport
{
    /// <summary>
    /// Daily valuation of a position that was already held at the close of the previous trading day.
    /// </summary>
    public class IbkrPriorPeriodPosition(XElement element)
    {
        public string Isin { get; } = (string?)element.Attribute("isin") ?? "";
        public string Conid { get; } = (string?)element.Attribute("conid") ?? "";
        public decimal FxRateToBase { get; } = DataHelper.ParseDecimal((string?)element.Attribute("fxRateToBase"));
        public int Multiplier { get; } = int.TryParse((string?)element.Attribute("multiplier"), out var multiplier) ? multiplier : 1;
        public DateTime? Date { get; } = DataHelper.ParseNullableDate((string?)element.Attribute("date"));

        /// <summary>Closing price of <see cref="Date"/>.</summary>
        public decimal Price { get; } = DataHelper.ParseDecimal((string?)element.Attribute("price"));

        /// <summary>
        /// Quantity held at the previous close, multiplied by the price change since then,
        /// in the currency of the security.
        /// </summary>
        public decimal PriorMtmPnl { get; } = DataHelper.ParseDecimal((string?)element.Attribute("priorMtmPnl"));
    }
}
