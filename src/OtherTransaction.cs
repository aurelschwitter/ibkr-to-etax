using IbkrToEtax.IbkrReport;

namespace IbkrToEtax
{
    /// <summary>
    /// Groups of transactions that are not part of the eCH-0196 data, in display order.
    /// </summary>
    public enum OtherTransactionCategory
    {
        Interest,
        PaymentInLieu,
        UnassignedDividend,
        DividendReversal,
        UnmatchedWithholdingTax,
        UnassignedTrade,
        Fee,
        DepositWithdrawal,
        Other
    }

    /// <summary>
    /// A transaction of the IBKR report that is not included in the eCH-0196 statement.
    /// It is listed in the PDF so that nothing from the report goes missing unnoticed. Currency trades
    /// are the exception: there are many of them and they are not relevant for the taxes.
    /// </summary>
    public record OtherTransaction(
        OtherTransactionCategory Category,
        DateTime Date,
        string Description,
        string Identifier,
        string Currency,
        decimal Amount,
        decimal? AmountChf,
        decimal? Quantity = null,
        decimal? UnitPrice = null)
    {
        public static OtherTransaction FromCashTransaction(IbkrCashTransaction transaction)
        {
            var category = Categorize(transaction);

            // The type is only obvious from the table heading for known categories
            string description = category == OtherTransactionCategory.Other
                ? $"{transaction.Type}: {transaction.Description}"
                : transaction.Description;

            return new OtherTransaction(
                category,
                FirstKnownDate(transaction.SettleDate, transaction.ReportDate, transaction.DateTime),
                description,
                FirstNonEmpty(transaction.Isin, transaction.Symbol),
                transaction.Currency,
                transaction.Amount,
                ToChf(transaction.Amount, transaction.Currency, transaction.FxRateToBase));
        }

        public static OtherTransaction FromTrade(IbkrTrade trade)
        {
            // Proceeds is the signed cash flow of the trade (negative for purchases)
            decimal amount = trade.Proceeds != 0 ? trade.Proceeds : -trade.TradeMoney;

            return new OtherTransaction(
                OtherTransactionCategory.UnassignedTrade,
                trade.TradeDate,
                FirstNonEmpty(trade.Description, trade.Symbol),
                FirstNonEmpty(trade.Isin, trade.Symbol),
                trade.Currency,
                amount,
                ToChf(amount, trade.Currency, trade.FxRateToBase),
                trade.Quantity,
                trade.TradePrice);
        }

        private static OtherTransactionCategory Categorize(IbkrCashTransaction transaction)
        {
            string type = transaction.Type;
            bool TypeContains(string text) => type.Contains(text, StringComparison.OrdinalIgnoreCase);

            if (type == "Dividends")
            {
                return transaction.Amount <= 0
                    ? OtherTransactionCategory.DividendReversal
                    : OtherTransactionCategory.UnassignedDividend;
            }

            if (TypeContains("In Lieu")) return OtherTransactionCategory.PaymentInLieu;
            if (TypeContains("Withholding")) return OtherTransactionCategory.UnmatchedWithholdingTax;
            if (TypeContains("Interest")) return OtherTransactionCategory.Interest;
            if (TypeContains("Deposits")) return OtherTransactionCategory.DepositWithdrawal;
            if (TypeContains("Fees")) return OtherTransactionCategory.Fee;
            return OtherTransactionCategory.Other;
        }

        private static decimal? ToChf(decimal amount, string currency, decimal fxRateToBase)
        {
            if (fxRateToBase != 0) return amount * fxRateToBase;
            return currency == "CHF" ? amount : null; // unknown exchange rate
        }

        private static DateTime FirstKnownDate(params DateTime[] dates) =>
            dates.FirstOrDefault(d => d != DateTime.MinValue);

        private static string FirstNonEmpty(string first, string second) =>
            string.IsNullOrEmpty(first) ? second : first;
    }
}
