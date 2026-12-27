using System;
using System.Collections.Generic;
using System.Linq;
using System.Transactions;
using System.Xml.Linq;
using IbkrToEtax.IbkrReport;
using Microsoft.Extensions.Logging;

namespace IbkrToEtax
{
    public class EchStatementBuilder(IbkrFlexReport ibkrReport, ILoggerFactory loggerFactory)
    {
        public const string CashSecurityName = "Cash Balance";

        // The first and last report date can be a few days off because of weekends and holidays
        private const int MaxOffsetDays = 7;

        private readonly ILogger _logger = loggerFactory.CreateLogger<EchStatementBuilder>();
        private readonly IbkrFlexReport _ibkrReport = ibkrReport;

        // Trades and cash transactions that made it into the statement
        private readonly HashSet<object> _includedTransactions = [];

        public static string GenerateEchId(string accountId, DateTime date, int sequenceNumber = 1)
        {
            // eCH-0196 Section 2.1: ID format
            // CH (country) + zeros + {accountId} + {YYYYMMDD} + {seq 2 digits}
            // Total length should be consistent with standard format
            string countryCode = "CH";
            string organizationId = "00000"; // 5-digit organization/clearing number

            // Pad account ID to fixed width (8 digits for client number)
            // If account has letters (like U14798214), keep them
            string customerNumber = accountId.Length <= 8
                ? accountId.PadLeft(8, '0')
                : accountId.Substring(accountId.Length - 8);

            // Add padding zeros between org and customer number to reach proper length
            int paddingZeros = 19 - (organizationId.Length + customerNumber.Length); // Total should be 19 chars before date
            string padding = new('0', Math.Max(0, paddingZeros));

            string dateStr = date.ToString("yyyyMMdd");
            string seqStr = sequenceNumber.ToString("D2");

            // Must start with alphanumeric (xs:ID requirement)
            return $"{countryCode}{organizationId}{padding}{customerNumber}{dateStr}{seqStr}";
        }

        public EchTaxStatement BuildEchTaxStatement()
        {
            var statement = new EchTaxStatement
            {
                Id = GenerateEchId(_ibkrReport.AccountId, _ibkrReport.EndDate),
                TaxPeriod = _ibkrReport.TaxYear,
                PeriodFrom = _ibkrReport.StartDate,
                PeriodTo = _ibkrReport.EndDate,
                Canton = _ibkrReport.Canton,
                ClientNumber = _ibkrReport.AccountId
            };

            var depot = new EchSecurityDepot { DepotNumber = _ibkrReport.AccountId };
            statement.Depots.Add(depot);

            // Process each position - use the latest (year-end) position for each symbol
            int positionId = 1;
            foreach (var summary in _ibkrReport.SummaryPerPositionList)
            {
                var security = BuildSecurity(summary, positionId++);
                depot.Securities.Add(security);

                if (GetStartingValue(summary) is { } startingValue)
                {
                    statement.StartingValues[security.PositionId] = startingValue;
                }
            }

            // Add cash position from the last EquitySummary of the period, which does not have to end on December 31st
            var yearEndEquitySummary = _ibkrReport.EquitySummaryList
                .Where(e => e.AccountId == _ibkrReport.AccountId &&
                    e.ReportDate.Date <= _ibkrReport.EndDate &&
                    e.ReportDate.Date >= _ibkrReport.EndDate.AddDays(-MaxOffsetDays))
                .MaxBy(e => e.ReportDate);

            decimal cashBalance = yearEndEquitySummary?.Cash ?? 0;

            // Interest is taxable even if there is no cash left at year-end
            if (cashBalance > 0 || _ibkrReport.InterestReceivedList.Count > 0)
            {
                var cashSecurity = new EchSecurity
                {
                    PositionId = positionId++,
                    Isin = "",
                    Country = "CH",
                    Currency = "CHF",
                    SecurityCategory = "OTHER",
                    SecurityName = CashSecurityName,
                    TaxValue = cashBalance > 0 ? new EchTaxValue
                    {
                        ReferenceDate = _ibkrReport.EndDate,
                        Quantity = 1,
                        UnitPrice = cashBalance,
                        Value = cashBalance
                    } : null
                };
                AddInterestAsPayments(cashSecurity, _ibkrReport.InterestReceivedList);
                depot.Securities.Add(cashSecurity);

                if (GetStartingCash() is { } startingCash)
                {
                    statement.StartingValues[cashSecurity.PositionId] = new StartingValue(1, startingCash, startingCash);
                }
            }

            ValidateStatement(statement, _ibkrReport);

            statement.OtherTransactions = CollectOtherTransactions();

            return statement;
        }

        private StartingValue? GetStartingValue(IbkrSummaryPerPosition summary)
        {
            decimal quantity = (summary.OpenPosition?.Quantity ?? 0) - summary.Trades.Sum(t => t.Quantity);
            if (quantity == 0) return null; // not held at the start

            // The first record of the period contains the price change since the last close before the period
            var first = summary.PriorPeriodPositions.Where(pp => pp.Date.HasValue).MinBy(pp => pp.Date);
            if (first == null || first.Multiplier == 0 || first.FxRateToBase == 0 ||
                first.Date < _ibkrReport.StartDate ||
                first.Date > _ibkrReport.StartDate.AddDays(MaxOffsetDays))
            {
                return null;
            }

            // Bond prices are a percentage of the nominal value, which is the quantity
            decimal priceFactor = summary.SecurityInfo.AssetCategory is "BOND" or "BILL" ? 0.01m : 1m;
            decimal units = quantity * first.Multiplier * priceFactor;

            decimal unitPrice = first.Price - first.PriorMtmPnl / units;
            if (unitPrice < 0) return null; // the quantity must be wrong, e.g. because of a split

            return new StartingValue(quantity, unitPrice, units * unitPrice * first.FxRateToBase);
        }

        private decimal? GetStartingCash()
        {
            if (_ibkrReport.IsFundedInPeriod) return 0;

            // Balances are as of the end of the day, so those within the period already contain its
            // first transactions. January 1st is the exception, because nothing is booked on that day.
            var startDate = _ibkrReport.StartDate;
            var latestDate = startDate is { Month: 1, Day: 1 } ? startDate : startDate.AddDays(-1);

            return _ibkrReport.EquitySummaryList
                .Where(e => e.AccountId == _ibkrReport.AccountId &&
                    e.ReportDate.Date <= latestDate &&
                    e.ReportDate.Date >= startDate.AddDays(-MaxOffsetDays))
                .MaxBy(e => e.ReportDate)?.Cash;
        }

        private List<OtherTransaction> CollectOtherTransactions()
        {
            // Everything that is not in the statement, rather than a list of known types, so that
            // unexpected transactions show up as well. Currency trades are left out on purpose.
            int currencyTradeCount = _ibkrReport.Trades.Count(t => t.IsCurrencyTrade);
            if (currencyTradeCount > 0)
            {
                _logger.LogInformation("{Count} currency trade(s) are neither included in the tax data nor listed in the PDF", currencyTradeCount);
            }

            var otherTransactions = _ibkrReport.CashTransactions
                .Where(ct => !_includedTransactions.Contains(ct))
                .Select(OtherTransaction.FromCashTransaction)
                .Concat(_ibkrReport.Trades
                    .Where(t => !t.IsCurrencyTrade && !_includedTransactions.Contains(t))
                    .Select(OtherTransaction.FromTrade))
                .OrderBy(t => t.Category)
                .ThenBy(t => t.Date)
                .ToList();

            foreach (var group in otherTransactions.GroupBy(t => t.Category))
            {
                _logger.LogWarning("{Count} transaction(s) of type {Category} are not included in the tax data, see \"Other transactions\" in the PDF",
                    group.Count(), group.Key);
            }

            return otherTransactions;
        }

        private void ValidateStatement(EchTaxStatement statement, IbkrFlexReport report)
        {
            var totalTaxValue = statement.GetTotalTaxValue();
            var ibkrTotalValue = report.GetTotalTaxValue();
            if (totalTaxValue != ibkrTotalValue)
            {
                _logger.LogError("Total tax value mismatch: eCH statement total {EchTotal}, IBKR report total {IbkrTotal}",
                    totalTaxValue, ibkrTotalValue);
                throw new Exception("Total tax value validation failed.");
            }
        }

        private EchSecurity BuildSecurity(IbkrSummaryPerPosition summary, int positionId)
        {
            // Only include NAV (TaxValue) if the position is from the year-end date
            DateTime reportDate = summary.OpenPosition?.ReportDate ?? default;
            DateTime reportEndDate = _ibkrReport.EndDate;
            bool isReportLastDatePosition = summary.OpenPosition == null || Math.Abs((reportDate - reportEndDate).TotalDays) == 0;

            // helper to calulate tax value
            // as the field positionValueInBase is not always available
            // fallback to manual calculation
            decimal taxValue = summary.OpenPosition != null ? summary.OpenPosition.GetPositionValue(_logger) : 0;

            var security = new EchSecurity
            {
                PositionId = positionId,
                Isin = summary.Isin ?? "",
                Country = DataHelper.MapCountry(summary.SecurityInfo.IssuerCountryCode),
                Currency = summary.SecurityInfo.Currency,
                SecurityCategory = DataHelper.MapSecurityCategory(summary.SecurityInfo.AssetCategory),
                SecurityName = summary.SecurityInfo.Description ?? summary.SecurityInfo.Symbol,
                TaxValue = isReportLastDatePosition ? new EchTaxValue
                {
                    ReferenceDate = reportEndDate,
                    Quantity = summary.OpenPosition?.Quantity ?? 0,
                    UnitPrice = summary.OpenPosition?.MarkPrice ?? 0,
                    Value = taxValue
                } : null
            };

            AddTradesAsStockMutations(security, summary.Trades);
            AddDividendsAsPayments(security, summary.DividendList, summary.WithholdingTaxList);

            return security;
        }

        private void AddTradesAsStockMutations(EchSecurity security, List<IbkrTrade> trades)
        {
            foreach (var trade in trades.OrderBy(t => t.TradeDate))
            {
                var tradeDate = trade.TradeDate;
                if (tradeDate == default) continue;

                var quantity = trade.Quantity;
                string name = quantity > 0 ? "Kauf" : "Verkauf"; // "Purchase" or "Sale"

                security.Stocks.Add(new EchStock
                {
                    ReferenceDate = tradeDate,
                    IsMutation = true,
                    Name = name,
                    Quantity = quantity, // signed per eCH-0196: negative for sales
                    UnitPrice = trade.TradePrice,
                    Value = Math.Abs(trade.TradeMoney)
                });
                _includedTransactions.Add(trade);
            }
        }

        private void AddDividendsAsPayments(EchSecurity security, List<IbkrCashTransaction> dividends, List<IbkrCashTransaction> withholdingTax)
        {
            foreach (var dividend in dividends)
            {
                DateTime settleDate = dividend.SettleDate;
                string actionID = dividend.ActionId;
                decimal netAmount = dividend.Amount;

                // Skip reversals
                if (netAmount <= 0) continue;

                decimal netAmountCHF = DataHelper.ConvertToCHF(dividend, _logger);
                decimal taxAmountCHF = FindMatchingWithholdingTax(settleDate, actionID, withholdingTax);
                decimal grossAmountCHF = netAmountCHF + taxAmountCHF;

                // Calculate additional withholding tax for USA (15% of gross amount for US securities)
                decimal additionalWithholdingTaxUSA = 0;
                if (security.Country == "US")
                {
                    // US tax treaty with Switzerland: 15% withholding on dividends
                    additionalWithholdingTaxUSA = grossAmountCHF * 0.15m;
                }

                // Determine GrossRevenueA vs GrossRevenueB based on security country
                // GrossRevenueA = Swiss securities (CH)
                // GrossRevenueB = Foreign securities (all others)
                decimal grossRevenueA = security.Country == "CH" ? grossAmountCHF : 0;
                decimal grossRevenueB = security.Country != "CH" ? grossAmountCHF : 0;

                security.Payments.Add(new EchPayment
                {
                    PaymentDate = dividend.SettleDate,
                    ExDate = dividend.ExDate,
                    Name = "Dividendenzahlung",
                    Quantity = 0,
                    Amount = grossAmountCHF,
                    GrossRevenueA = grossRevenueA,
                    GrossRevenueB = grossRevenueB,
                    WithHoldingTaxClaim = taxAmountCHF,
                    AdditionalWithHoldingTaxUSA = additionalWithholdingTaxUSA
                });
                _includedTransactions.Add(dividend);
            }
        }

        private void AddInterestAsPayments(EchSecurity cashSecurity, List<IbkrCashTransaction> interestReceived)
        {
            foreach (var interest in interestReceived.OrderBy(i => i.SettleDate))
            {
                // Corrections are booked as negative amounts and are kept, so that the total is correct
                decimal amountCHF = DataHelper.ConvertToCHF(interest, _logger);

                cashSecurity.Payments.Add(new EchPayment
                {
                    PaymentDate = interest.SettleDate,
                    Name = "Zinszahlung",
                    Quantity = 0,
                    Amount = interest.Amount,
                    Currency = interest.Currency,
                    ExchangeRate = interest.FxRateToBase,
                    // IBKR does not deduct Swiss withholding tax (Verrechnungssteuer),
                    // so interest is always GrossRevenueB
                    GrossRevenueB = amountCHF
                });
                _includedTransactions.Add(interest);
            }
        }

        private decimal FindMatchingWithholdingTax(DateTime settleDate, string actionID, List<IbkrCashTransaction> withholdingTax)
        {
            var taxTransactions = withholdingTax
                .Where(wt => wt.SettleDate == settleDate && wt.ActionId == actionID)
                .ToList();

            _includedTransactions.UnionWith(taxTransactions);

            return Math.Abs(taxTransactions.Sum(wt => DataHelper.ConvertToCHF(wt, _logger)));
        }
    }
}
