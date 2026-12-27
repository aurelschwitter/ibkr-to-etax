using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using IbkrToEtax.IbkrReport;
using Xunit;

namespace IbkrToEtax.Tests
{
    public sealed class PdfItemTablesTests : IDisposable
    {
        private const string OtherTransactionsHeading = "Other transactions (not included in the tax data)";

        private readonly string _directory = Directory.CreateTempSubdirectory("ibkr-to-etax-tests").FullName;

        public void Dispose() => Directory.Delete(_directory, recursive: true);

        [Fact]
        public void SampleData_ListsAllItems_BeforeBarcodePages()
        {
            var doc = XDocument.Load(Path.Combine("TestData", "sample-ibkr-data.xml"));
            var (pages, _, _) = Generate(BuildStatement(doc));

            string items = string.Join("\n", pages.Skip(1).SkipLast(1));
            Assert.Contains("APPLE INC", items);
            Assert.Contains("US0378331005", items);
            Assert.Contains("MICROSOFT CORP", items);
            Assert.Contains("US5949181045", items);
            Assert.Contains("Cash Balance", items);
            Assert.Matches(@"2024-01-01 Starting value 0 - 0\.00\s+2024-03-15 Buy", items);
            Assert.Matches(@"2024-03-15 Buy 10 - 145\.00 1'450\.00", items);
            Assert.Matches(@"2024-05-15 Dividend 0\.00 2\.04 0\.31 0\.00", items);
            Assert.Matches(@"2024-12-31 Year-end value 15 - 380\.00 4'845\.00", items);
            Assert.Matches(@"Total 6'409\.64 0\.00 14\.44 1\.52 0\.00", items);
            Assert.Matches(@"2024-09-05 Interest USD 1\.20 0\.00 1\.02 0\.00 0\.00", items);

            // Everything is assigned to a security
            Assert.DoesNotContain(OtherTransactionsHeading, items);

            // Only the page identification is text on the barcode page
            Assert.Equal($"Page {pages.Count} of {pages.Count}", pages[^1].Trim());
        }

        [Fact]
        public void ManyItems_SpanPages_WithoutLosingRows()
        {
            var statement = new EchTaxStatement
            {
                Id = "CH0000000000000U123452024123101",
                TaxPeriod = 2024,
                PeriodFrom = new DateTime(2024, 1, 1),
                PeriodTo = new DateTime(2024, 12, 31),
                Canton = "ZH",
                ClientNumber = "U12345"
            };
            var depot = new EchSecurityDepot { DepotNumber = "U12345" };
            statement.Depots.Add(depot);

            for (int i = 1; i <= 40; i++)
            {
                var security = new EchSecurity
                {
                    PositionId = i,
                    Isin = $"US{i:D10}",
                    Country = "US",
                    Currency = "USD",
                    SecurityCategory = "SHARE",
                    SecurityName = $"COMPANY {i:D3}",
                    TaxValue = new EchTaxValue { ReferenceDate = statement.PeriodTo, Quantity = i, UnitPrice = 10, Value = i * 8.5m }
                };
                int trades = i == 7 ? 100 : 1;
                for (int t = 1; t <= trades; t++)
                {
                    security.Stocks.Add(new EchStock
                    {
                        ReferenceDate = new DateTime(2024, 1, 1).AddDays(t),
                        IsMutation = true,
                        Name = "Kauf",
                        Quantity = i * 1000 + t,
                        UnitPrice = 1.2345m,
                        Value = 100
                    });
                }
                depot.Securities.Add(security);
            }

            var (pages, pdfPath, xmlPath) = Generate(statement);
            string text = string.Join("\n", pages);

            foreach (var security in depot.Securities)
            {
                Assert.Contains(security.SecurityName, text);
                foreach (var stock in security.Stocks)
                {
                    string quantity = stock.Quantity.ToString("#,##0", CultureInfo.InvariantCulture).Replace(',', '\'');
                    Assert.Single(Regex.Matches(text, $@"{stock.ReferenceDate:yyyy-MM-dd} Buy {quantity} USD 1\.2345 100\.00"));
                }
            }

            // Title and column names are repeated on every page of a long table
            var longTablePages = pages.Where(p => p.Contains("COMPANY 007")).ToList();
            Assert.True(longTablePages.Count > 1);
            Assert.All(longTablePages, p => Assert.Contains("Unit price", p));

            AssertValid(pdfPath, xmlPath, pages.Count);
        }

        [Fact]
        public void Securities_ShowStartingValue_ThenTransactions_ThenYearEndValue()
        {
            var doc = CreateReport(
                openPositions: """
                    <OpenPosition currency="USD" fxRateToBase="0.85" conid="1" isin="US0000000001" reportDate="2024-12-31" position="30" markPrice="10" positionValueInBase="255" levelOfDetail="SUMMARY" />
                    """,
                trades: """
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" conid="1" isin="US0000000001" tradeDate="2024-01-01" quantity="15" tradePrice="10" tradeMoney="150" />
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" conid="1" isin="US0000000001" tradeDate="2024-12-31" quantity="-5" tradePrice="10" tradeMoney="-50" />
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" conid="2" isin="US0000000002" tradeDate="2024-05-01" quantity="-7" tradePrice="10" tradeMoney="-70" />
                    """,
                securities: """
                    <SecurityInfo assetCategory="STK" description="ACME INC" conid="1" isin="US0000000001" currency="USD" issuerCountryCode="US" />
                    <SecurityInfo assetCategory="STK" description="SOLD INC" conid="2" isin="US0000000002" currency="USD" issuerCountryCode="US" />
                    """);
            var equity = doc.Descendants("EquitySummaryInBase").Single();
            equity.Elements().Single().SetAttributeValue("cash", "900");
            equity.AddFirst(XElement.Parse("""<EquitySummaryByReportDateInBase accountId="U12345" reportDate="2023-12-29" cash="1234.5" />"""));

            var (pages, _, xmlPath) = Generate(BuildStatement(doc));
            string text = string.Join("\n", pages);

            // Sales are negative in the XML, the value has no sign
            Assert.Equal([("Kauf", "15", "150"), ("Verkauf", "-5", "50"), ("Verkauf", "-7", "70")],
                XDocument.Load(xmlPath).Descendants().Where(e => e.Name.LocalName == "stock")
                    .Select(e => (e.Attribute("name")!.Value, e.Attribute("quantity")!.Value, e.Attribute("value")!.Value)));

            // 30 at year-end - 15 bought + 5 sold
            Assert.Matches(@"2024-01-01 Starting value 20 USD n/a n/a\s+2024-01-01 Buy 15 .*\s+2024-12-31 Sell -5 .*\s+2024-12-31 Year-end value 30 USD", text);
            // Sold completely during the year
            Assert.Matches(@"2024-01-01 Starting value 7 USD n/a n/a\s+2024-05-01 Sell -7 .*\s+2024-12-31 Year-end value 0 USD", text);
            Assert.Matches(@"2024-01-01 Starting value 1 CHF 1'234\.50 1'234\.50\s+2024-12-31 Year-end value 1 CHF 900\.00 900\.00", text);
        }

        [Theory]
        [InlineData("2024-01-02", "20 USD 100.00 1'700.00")] // 20 * 100 * 0.85
        [InlineData("2024-02-01", "20 USD n/a n/a")] // too late to tell the price at the start
        public void StartingPrice_IsDerivedFromFirstPriorPeriodPosition(string firstDate, string expected)
        {
            var doc = CreateReport(
                openPositions: """
                    <OpenPosition currency="USD" fxRateToBase="0.85" conid="1" isin="US0000000001" reportDate="2024-12-31" position="30" markPrice="10" positionValueInBase="255" levelOfDetail="SUMMARY" />
                    """,
                trades: """
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" conid="1" isin="US0000000001" tradeDate="2024-01-02" quantity="10" tradePrice="10" tradeMoney="100" />
                    """,
                securities: """<SecurityInfo assetCategory="STK" description="ACME INC" conid="1" isin="US0000000001" currency="USD" issuerCountryCode="US" />""");
            // Closed at 103, up 3 since the previous close, for the 20 shares held before the trade
            doc.Descendants("FlexStatement").Single().Add(XElement.Parse($"""
                <PriorPeriodPositions>
                  <PriorPeriodPosition isin="US0000000001" conid="1" fxRateToBase="0.8" multiplier="1" date="2024-03-01" price="200" priorMtmPnl="7" />
                  <PriorPeriodPosition isin="US0000000001" conid="1" fxRateToBase="0.85" multiplier="1" date="{firstDate}" price="103" priorMtmPnl="60" />
                </PriorPeriodPositions>
                """));

            string text = string.Join("\n", Generate(BuildStatement(doc)).Pages);

            Assert.Contains($"2024-01-01 Starting value {expected}", text);
        }

        [Theory]
        [InlineData("BOND")]
        [InlineData("BILL")]
        public void StartingValue_OfBonds_UsesPriceInPercent(string assetCategory)
        {
            var doc = CreateReport(
                openPositions: $"""
                    <OpenPosition currency="USD" fxRateToBase="0.85" assetCategory="{assetCategory}" conid="1" isin="US0000000001" reportDate="2024-12-31" position="10000" markPrice="99" positionValueInBase="8415" levelOfDetail="SUMMARY" />
                    """,
                securities: $"""<SecurityInfo assetCategory="{assetCategory}" description="ACME 2030" conid="1" isin="US0000000001" currency="USD" issuerCountryCode="US" />""");
            // Closed at 98.5 percent, up 0.5 percent of the nominal value of 10,000
            doc.Descendants("FlexStatement").Single().Add(XElement.Parse("""
                <PriorPeriodPositions>
                  <PriorPeriodPosition isin="US0000000001" conid="1" fxRateToBase="0.85" multiplier="1" date="2024-01-02" price="98.5" priorMtmPnl="50" />
                </PriorPeriodPositions>
                """));

            var startingValue = Assert.Single(BuildStatement(doc).StartingValues).Value;

            Assert.Equal(new StartingValue(10000, 98, 8330), startingValue); // 10,000 * 98% * 0.85
        }

        [Theory]
        [InlineData("2024-01-01", "2022-01-01", "2023-12-29", 700)] // last balance before the period
        [InlineData("2024-01-01", "2022-01-01", "2024-01-01", 700)] // nothing is booked on January 1st
        [InlineData("2024-01-01", "2022-01-01", "2024-01-02", null)] // may contain transactions of the period
        [InlineData("2024-01-01", "2022-01-01", "2023-12-01", null)] // too old
        [InlineData("2024-03-04", "2024-03-04", "2024-03-05", 0)] // funded in the period
        [InlineData("2024-03-04", "2024-03-01", "2024-03-04", null)] // funded before, balance unknown
        public void StartingCash_DoesNotContainTransactionsOfThePeriod(string fromDate, string dateFunded, string reportDate, int? expected)
        {
            var doc = CreateReport();
            doc.Descendants("FlexStatement").Single().SetAttributeValue("fromDate", fromDate);
            doc.Descendants("AccountInformation").Single().SetAttributeValue("dateFunded", dateFunded);
            var equity = doc.Descendants("EquitySummaryInBase").Single();
            equity.Elements().Single().SetAttributeValue("cash", "900");
            equity.AddFirst(XElement.Parse($"""<EquitySummaryByReportDateInBase accountId="U12345" reportDate="{reportDate}" cash="700" />"""));

            var statement = BuildStatement(doc);

            int cashPositionId = statement.Depots[0].Securities.Single(s => s.SecurityName == EchStatementBuilder.CashSecurityName).PositionId;
            Assert.Equal((decimal?)expected, statement.StartingValues.GetValueOrDefault(cashPositionId)?.ValueChf);
        }

        [Theory]
        [InlineData("2024-12-31", "2024-12-31")]
        [InlineData("2024-12-25", "2024-12-25")] // exported before the end of the year
        [InlineData("2024-12-29", "2024-12-27")] // ends on a weekend
        public void YearEndCash_IsTheLastBalanceOfThePeriod(string toDate, string lastReportDate)
        {
            var doc = CreateReport();
            doc.Descendants("FlexStatement").Single().SetAttributeValue("toDate", toDate);
            var last = doc.Descendants("EquitySummaryByReportDateInBase").Single();
            last.SetAttributeValue("reportDate", lastReportDate);
            last.SetAttributeValue("cash", "900");
            last.AddBeforeSelf(XElement.Parse("""<EquitySummaryByReportDateInBase accountId="U12345" reportDate="2024-12-24" cash="700" />"""));

            var cash = BuildStatement(doc).Depots[0].Securities.Single(s => s.SecurityName == EchStatementBuilder.CashSecurityName);

            Assert.Equal(900, cash.TaxValue!.Value);
            Assert.Equal(DateTime.Parse(toDate, CultureInfo.InvariantCulture), cash.TaxValue.ReferenceDate);
        }

        [Fact]
        public void OutdatedCashBalance_IsRejected()
        {
            var doc = CreateReport();
            var last = doc.Descendants("EquitySummaryByReportDateInBase").Single();
            last.SetAttributeValue("reportDate", "2024-06-28");
            last.SetAttributeValue("cash", "900");

            Assert.Throws<Exception>(() => BuildStatement(doc));
        }

        [Fact]
        public void German_TranslatesPdf_ButNotXml()
        {
            var statement = BuildStatement(CreateReportWithOtherTransactions());
            string englishXml = File.ReadAllText(Generate(statement).XmlPath);

            var (pages, pdfPath, xmlPath) = Generate(statement, "DE");
            string text = string.Join("\n", pages);

            Assert.Contains("eCH-0196 Steuerauszug - Zusammenfassung", text);
            Assert.Matches(@"2024-02-01 Kauf 10 USD", text);
            Assert.Matches(@"2024-03-01 Dividende 0\.00 85\.00", text);
            Assert.Contains("Weitere Transaktionen (nicht in den Steuerdaten enthalten)", text);
            Assert.Contains("Gebühren", text);
            Assert.Contains($"Seite 1 von {pages.Count}", text);
            Assert.DoesNotMatch("Buy|Starting|Year-end|Securities|Page", text);

            Assert.Equal(englishXml, File.ReadAllText(xmlPath));
            AssertValid(pdfPath, xmlPath, pages.Count);
        }

        [Theory]
        [InlineData("en", "generated by the software tool ibkr-to-etax (https://github.com/aurelschwitter/ibkr-to-etax). The submitter is solely responsible for the accuracy")]
        [InlineData("de", "mit dem Software-Tool ibkr-to-etax (https://github.com/aurelschwitter/ibkr-to-etax) erstellt. Für die Richtigkeit der in diesem Bericht enthaltenen Daten")]
        public void SummaryPage_ContainsDisclaimer(string language, string expected)
        {
            var doc = XDocument.Load(Path.Combine("TestData", "sample-ibkr-data.xml"));

            var (pages, pdfPath, _) = Generate(BuildStatement(doc), language);

            Assert.Contains(expected, Regex.Replace(pages[0], @"\s+", " "));

            using var pdf = new PdfDocument(new PdfReader(pdfPath));
            var link = Assert.IsType<iText.Kernel.Pdf.Annot.PdfLinkAnnotation>(Assert.Single(pdf.GetPage(1).GetAnnotations()));
            Assert.Equal("https://github.com/aurelschwitter/ibkr-to-etax", link.GetAction().GetAsString(PdfName.URI).ToUnicodeString());
        }

        [Fact]
        public void AllLanguages_HaveTheSameTexts()
        {
            var resources = new System.Resources.ResourceManager("IbkrToEtax.PdfStrings", typeof(PdfStrings).Assembly);
            Dictionary<string, string> Load(CultureInfo culture) => resources.GetResourceSet(culture, true, false)!
                .Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string)e.Value!);
            static string[] Placeholders(string text) => Regex.Matches(text, @"\{\d\}").Select(m => m.Value).Order().ToArray();

            var english = Load(CultureInfo.InvariantCulture);
            foreach (var language in PdfStrings.SupportedLanguages.Where(l => l != PdfStrings.DefaultLanguage))
            {
                var translated = Load(CultureInfo.GetCultureInfo(language));
                Assert.Equal(english.Keys.Order(), translated.Keys.Order());
                Assert.All(english, e => Assert.Equal(Placeholders(e.Value), Placeholders(translated[e.Key])));
            }

            // Titles are looked up by the name of the category
            Assert.All(Enum.GetNames<OtherTransactionCategory>(), name => Assert.Contains($"Other_{name}", english.Keys));
        }

        [Fact]
        public void UnsupportedLanguage_IsRejected() => Assert.Throws<ArgumentException>(() => new PdfStrings("fr"));

        [Fact]
        public void IncompleteSecurities_AreListed()
        {
            var statement = new EchTaxStatement { Id = "CH0000000000000U123452024123101", Canton = "ZH" };
            var depot = new EchSecurityDepot { DepotNumber = "U12345" };
            depot.Securities.Add(new EchSecurity { PositionId = 1, SecurityName = "NOTHING HELD", SecurityCategory = "SHARE" });
            statement.Depots.Add(depot);

            string text = string.Join("\n", Generate(statement).Pages);

            Assert.Contains("NOTHING HELD", text);
            Assert.Contains("ISIN: - Country: - Currency: -", text);
            Assert.Contains("No transactions", text);
        }

        [Fact]
        public void OtherTransactions_AreListedOnce_AndNotPartOfTheTaxData()
        {
            var statement = BuildStatement(CreateReportWithOtherTransactions());

            (OtherTransactionCategory, string)[] expected =
            [
                (OtherTransactionCategory.Interest, "DEBIT INTEREST"),
                (OtherTransactionCategory.PaymentInLieu, "PIL ACME"),
                (OtherTransactionCategory.UnassignedDividend, "DIV UNKNOWN"),
                (OtherTransactionCategory.DividendReversal, "REVERSAL ACME"),
                (OtherTransactionCategory.UnmatchedWithholdingTax, "TAX ON INTEREST"),
                (OtherTransactionCategory.UnassignedTrade, "UNKNOWN CORP"),
                (OtherTransactionCategory.Fee, "SNAPSHOT FEE"),
                (OtherTransactionCategory.DepositWithdrawal, "WIRE IN"),
                (OtherTransactionCategory.Other, "Price Adjustments: SOMETHING NEW"),
            ];
            Assert.Equal(expected, statement.OtherTransactions.Select(t => (t.Category, t.Description)));

            var (pages, pdfPath, xmlPath) = Generate(statement);
            string text = string.Join("\n", pages);
            int heading = text.IndexOf(OtherTransactionsHeading, StringComparison.Ordinal);
            Assert.True(heading > 0);
            Assert.DoesNotContain("EUR.CHF", text);
            Assert.Single(pages, p => p.StartsWith(OtherTransactionsHeading)); // always on a new page

            string xml = File.ReadAllText(xmlPath);
            foreach (var (_, description) in expected)
            {
                Assert.Single(Regex.Matches(text[heading..], Regex.Escape(description)));
                Assert.DoesNotContain(description, text[..heading]);
                Assert.DoesNotContain(description, xml);
            }

            // -10 USD at 0.85, and a fee without an exchange rate
            Assert.Matches(@"DEBIT INTEREST - USD -10\.00 -8\.50", text);
            Assert.Matches(@"SNAPSHOT FEE - USD -5\.00 n/a", text);

            // Only the regular ACME dividend and the interest received count: (85 + 15) and 200 USD at 0.85
            Assert.Equal(85m + 170m, statement.GetTotalGrossRevenueB());
            Assert.DoesNotContain("CREDIT INTEREST", text[heading..]);
            Assert.Matches(@"2024-04-01 Interest USD 200\.00 0\.00 170\.00", text[..heading]);

            AssertValid(pdfPath, xmlPath, pages.Count);
        }

        [Fact]
        public void EveryTransactionExceptCurrencyTrades_IsEitherInTheStatementOrListedAsOther()
        {
            var report = new IbkrFlexReport(CreateReportWithOtherTransactions(), TestLoggerFactory.Create());
            var statement = new EchStatementBuilder(report, TestLoggerFactory.Create()).BuildEchTaxStatement();
            var securities = statement.Depots[0].Securities;

            // One withholding tax entry is part of the ACME dividend payment
            int included = securities.Sum(s => s.Stocks.Count + s.Payments.Count) + 1;

            Assert.Equal(report.Trades.Count(t => !t.IsCurrencyTrade) + report.CashTransactions.Count, included + statement.OtherTransactions.Count);
        }

        [Fact]
        public void SummaryRows_AreOnlyUsedForTypesWithoutDetails()
        {
            var doc = CreateReport(cashTransactions: """
                <CashTransaction currency="CHF" fxRateToBase="1" type="Other Fees" description="DETAILED" settleDate="2024-02-01" amount="-1" levelOfDetail="DETAIL" />
                <CashTransaction currency="CHF" fxRateToBase="1" type="Other Fees" description="REPEATED" settleDate="2024-02-01" amount="-1" levelOfDetail="SUMMARY" />
                <CashTransaction currency="CHF" fxRateToBase="1" type="Broker Interest Paid" description="SUMMARY ONLY" settleDate="2024-02-01" amount="-2" levelOfDetail="SUMMARY" />
                """);

            Assert.Equal(["SUMMARY ONLY", "DETAILED"], BuildStatement(doc).OtherTransactions.Select(t => t.Description));
        }

        [Fact]
        public void SecuritiesWithoutIsin_OnlyGetTheirOwnTradesAndPositions()
        {
            var doc = CreateReport(
                openPositions: """
                    <OpenPosition currency="USD" fxRateToBase="0.85" assetCategory="OPT" conid="101" isin="" reportDate="2024-12-31" position="1" markPrice="1" positionValueInBase="85" levelOfDetail="SUMMARY" />
                    <OpenPosition currency="USD" fxRateToBase="0.85" assetCategory="OPT" conid="102" isin="" reportDate="2024-12-31" position="2" markPrice="2" positionValueInBase="340" levelOfDetail="SUMMARY" />
                    """,
                trades: """
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="OPT" symbol="CALL" conid="101" isin="" tradeDate="2024-02-01" quantity="1" tradePrice="1" tradeMoney="100" proceeds="-100" />
                    <Trade currency="USD" fxRateToBase="0.85" assetCategory="OPT" symbol="PUT" conid="102" isin="" tradeDate="2024-02-02" quantity="2" tradePrice="2" tradeMoney="400" proceeds="-400" />
                    <Trade currency="CHF" fxRateToBase="1" assetCategory="CASH" symbol="EUR.CHF" conid="103" isin="" tradeDate="2024-02-03" quantity="1000" tradePrice="0.95" tradeMoney="950" proceeds="-950" />
                    """,
                securities: """
                    <SecurityInfo assetCategory="OPT" symbol="CALL" description="CALL OPTION" conid="101" isin="" currency="USD" issuerCountryCode="US" />
                    <SecurityInfo assetCategory="OPT" symbol="PUT" description="PUT OPTION" conid="102" isin="" currency="USD" issuerCountryCode="US" />
                    """);

            var statement = BuildStatement(doc);
            var securities = statement.Depots[0].Securities;

            Assert.Equal(["CALL OPTION", "PUT OPTION"], securities.Select(s => s.SecurityName));
            Assert.Equal([1m, 2m], securities.Select(s => Assert.Single(s.Stocks).Quantity));
            Assert.Equal([85m, 340m], securities.Select(s => s.TaxValue!.Value));
            Assert.Empty(statement.OtherTransactions); // currency trades are not listed
        }

        [Fact]
        public void GeneratedFromXmlOnly_StatesThatOtherTransactionsAreUnknown()
        {
            var doc = XDocument.Load(Path.Combine("TestData", "sample-ibkr-data.xml"));
            var (_, _, xmlPath) = Generate(BuildStatement(doc));
            string pdfPath = Path.Combine(_directory, "xml-only.pdf");

            PdfBarcodeGenerator.GeneratePdfWithBarcodes(xmlPath, pdfPath);

            Assert.Contains("generated from the eCH-0196 XML only", string.Join("\n", ReadPages(pdfPath)));
        }

        [Fact]
        public void Amounts_DoNotDependOnTheSystemCulture()
        {
            var doc = XDocument.Load(Path.Combine("TestData", "sample-ibkr-data.xml"));
            var statement = BuildStatement(doc);
            var expected = Generate(statement).Pages;

            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                Assert.Equal(expected, Generate(statement).Pages);
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        private static void AssertValid(string pdfPath, string xmlPath, int pageCount)
        {
            var result = PdfValidator.ValidatePdf(pdfPath);

            Assert.Empty(result.Errors);
            Assert.True(result.IsValid);
            Assert.Equal(pageCount, result.Metadata["PageCount"]);
            Assert.Equal(File.ReadAllText(xmlPath), result.ExtractedXml!.TrimStart('﻿'));
        }

        private static EchTaxStatement BuildStatement(XDocument doc)
        {
            var report = new IbkrFlexReport(doc, TestLoggerFactory.Create());
            return new EchStatementBuilder(report, TestLoggerFactory.Create()).BuildEchTaxStatement();
        }

        private (List<string> Pages, string PdfPath, string XmlPath) Generate(EchTaxStatement statement, string language = "en")
        {
            string xmlPath = Path.Combine(_directory, "statement.xml");
            string pdfPath = Path.Combine(_directory, "statement.pdf");
            EchXmlGenerator.GenerateEchXml(statement).Save(xmlPath);
            PdfBarcodeGenerator.GeneratePdfWithBarcodes(xmlPath, pdfPath, otherTransactions: statement.OtherTransactions, startingValues: statement.StartingValues, language: language);
            return (ReadPages(pdfPath), pdfPath, xmlPath);
        }

        private static List<string> ReadPages(string pdfPath)
        {
            using var pdf = new PdfDocument(new PdfReader(pdfPath));
            return Enumerable.Range(1, pdf.GetNumberOfPages())
                .Select(i => Regex.Replace(PdfTextExtractor.GetTextFromPage(pdf.GetPage(i)), " +", " "))
                .ToList();
        }

        private static XDocument CreateReportWithOtherTransactions() => CreateReport(
            trades: """
                <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" symbol="ACME" description="ACME INC" conid="1" isin="US0000000001" tradeDate="2024-02-01" quantity="10" tradePrice="100" tradeMoney="1000" proceeds="-1000" />
                <Trade currency="USD" fxRateToBase="0.85" assetCategory="STK" symbol="UNKN" description="UNKNOWN CORP" conid="2" isin="US0000000002" tradeDate="2024-02-01" quantity="1" tradePrice="10" tradeMoney="10" proceeds="-10" />
                <Trade currency="CHF" fxRateToBase="1" assetCategory="CASH" symbol="EURCHF" description="EUR.CHF" conid="3" isin="" tradeDate="2024-02-01" quantity="1000" tradePrice="0.95" tradeMoney="950" proceeds="-950" />
                """,
            cashTransactions: """
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Dividends" description="DIV ACME" conid="1" isin="US0000000001" settleDate="2024-03-01" amount="85" actionID="A1" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Withholding Tax" description="TAX ACME" conid="1" isin="US0000000001" settleDate="2024-03-01" amount="-15" actionID="A1" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Dividends" description="REVERSAL ACME" conid="1" isin="US0000000001" settleDate="2024-04-01" amount="-20" actionID="A2" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Dividends" description="DIV UNKNOWN" conid="2" isin="US0000000002" settleDate="2024-04-01" amount="3" actionID="A3" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Withholding Tax" description="TAX ON INTEREST" settleDate="2024-04-01" amount="-4" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Payment In Lieu Of Dividends" description="PIL ACME" conid="1" isin="US0000000001" settleDate="2024-04-01" amount="7" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Broker Interest Received" description="CREDIT INTEREST" settleDate="2024-04-01" amount="200" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" fxRateToBase="0.85" type="Broker Interest Paid" description="DEBIT INTEREST" settleDate="2024-04-01" amount="-10" levelOfDetail="DETAIL" />
                <CashTransaction currency="USD" type="Other Fees" description="SNAPSHOT FEE" settleDate="2024-04-01" amount="-5" levelOfDetail="DETAIL" />
                <CashTransaction currency="CHF" fxRateToBase="1" type="Deposits/Withdrawals" description="WIRE IN" settleDate="2024-01-03" amount="5000" levelOfDetail="DETAIL" />
                <CashTransaction currency="CHF" fxRateToBase="1" type="Price Adjustments" description="SOMETHING NEW" settleDate="2024-04-01" amount="6" levelOfDetail="DETAIL" />
                """,
            securities: """
                <SecurityInfo assetCategory="STK" symbol="ACME" description="ACME INC" conid="1" isin="US0000000001" currency="USD" issuerCountryCode="US" />
                """);

        private static XDocument CreateReport(string openPositions = "", string trades = "", string cashTransactions = "",
            string securities = """<SecurityInfo symbol="DUMMY" />""") => XDocument.Parse($"""
            <FlexQueryResponse>
              <FlexStatements>
                <FlexStatement accountId="U12345" fromDate="2024-01-01" toDate="2024-12-31">
                  <AccountInformation accountId="U12345" currency="CHF" state="CH-ZH" dateFunded="2022-01-01" />
                  <EquitySummaryInBase>
                    <EquitySummaryByReportDateInBase accountId="U12345" reportDate="2024-12-31" cash="0" />
                  </EquitySummaryInBase>
                  <OpenPositions>{openPositions}</OpenPositions>
                  <Trades>{trades}</Trades>
                  <CashTransactions>{cashTransactions}</CashTransactions>
                  <SecuritiesInfo>{securities}</SecuritiesInfo>
                </FlexStatement>
              </FlexStatements>
            </FlexQueryResponse>
            """);
    }
}
