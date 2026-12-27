using System.Globalization;
using System.Xml.Linq;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Layout;
using iText.Layout.Borders;
using iText.Layout.Element;
using iText.Layout.Properties;

namespace IbkrToEtax
{
    /// <summary>
    /// Adds the individual items of a tax statement to the PDF: one table per security with its
    /// starting value, trades, payments and year-end value, followed by the transactions that are not part of
    /// the eCH-0196 data.
    /// </summary>
    public class PdfItemTables
    {
        private const float FONT_SIZE = 8;
        private const float HEADING_FONT_SIZE = 14;

        // Longer tables are split across pages instead of being moved to the next page as a whole
        private const int MAX_ROWS_KEPT_TOGETHER = 25;

        private const string EMPTY = "-";

        // Separates the currency from the number in the column before, which it does not belong to
        private const float CURRENCY_PADDING_LEFT = 12;

        // Swiss number format, independent of the system culture: 1'234.50
        private static readonly NumberFormatInfo SwissFormat = new() { NumberGroupSeparator = "'" };

        private static readonly XNamespace Ech = "http://www.ech.ch/xmlns/eCH-0196/2";
        private static readonly Color HeaderColor = new DeviceGray(0.85f);
        private static readonly Color ColumnHeaderColor = new DeviceGray(0.94f);
        private static readonly Border RowBorder = new SolidBorder(new DeviceGray(0.75f), 0.5f);

        private static readonly (string NameKey, float Width, bool IsNumber)[] SecurityColumns =
        [
            ("Column_Date", 7.5f, false),
            ("Column_Transaction", 16, false),
            ("Column_Quantity", 8, true),
            ("Column_Currency", 7.5f, false),
            ("Column_UnitPrice", 8.5f, true),
            ("Column_Amount", 10, true),
            ("Column_TaxValue", 10, true),
            ("Column_GrossRevenueA", 8, true),
            ("Column_GrossRevenueB", 8, true),
            ("Column_WithholdingTax", 8, true),
            ("Column_AdditionalUsTax", 8, true),
        ];

        private static readonly (string NameKey, float Width, bool IsNumber)[] CashColumns =
        [
            ("Column_Date", 8, false),
            ("Column_Description", 45.5f, false),
            ("Column_Identifier", 13, false),
            ("Column_Currency", 7.5f, false),
            ("Column_Amount", 13, true),
            ("Column_AmountChf", 13, true),
        ];

        private static readonly (string NameKey, float Width, bool IsNumber)[] TradeColumns =
        [
            ("Column_Date", 8, false),
            ("Column_Description", 24.5f, false),
            ("Column_Identifier", 13, false),
            ("Column_Quantity", 11, true),
            ("Column_UnitPrice", 10, true),
            ("Column_Currency", 7.5f, false),
            ("Column_Proceeds", 13, true),
            ("Column_ProceedsChf", 13, true),
        ];

        private readonly Document _document;
        private readonly PdfStrings _strings;
        private readonly PdfFont _font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        private readonly PdfFont _boldFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);

        private PdfItemTables(Document document, PdfStrings strings)
        {
            _strings = strings;
            _document = document;
        }

        /// <summary>
        /// Adds all item tables to the document, starting at its current position.
        /// </summary>
        /// <param name="otherTransactions">
        /// Transactions that are not part of the eCH-0196 data, or null if they are unknown
        /// because the PDF is generated from an eCH-0196 XML only.
        /// </param>
        /// <param name="startingValues">Known values at the start of the period by position ID.</param>
        public static void AddTo(Document document, PdfStrings strings, string xmlContent, IReadOnlyList<OtherTransaction>? otherTransactions, IReadOnlyDictionary<int, StartingValue>? startingValues)
        {
            var root = XDocument.Parse(xmlContent).Root!;
            var tables = new PdfItemTables(document, strings);

            tables.AddSecurities(root, startingValues);
            tables.AddOtherTransactions(otherTransactions);
        }

        private void AddSecurities(XElement root, IReadOnlyDictionary<int, StartingValue>? startingValues)
        {
            AddHeading(_strings["Securities_Heading"]);
            AddNote(_strings["Securities_Note"]);

            var securities = root.Descendants(Ech + "security")
                .OrderBy(s => (int?)s.Attribute("positionId") ?? int.MaxValue);

            foreach (var security in securities)
            {
                var startingValue = startingValues?.GetValueOrDefault((int?)security.Attribute("positionId") ?? 0);
                AddSecurity(security, Attr(root, "periodFrom"), startingValue);
            }

            AddTotals(root);
        }

        private void AddSecurity(XElement security, string periodFrom, StartingValue? startingValue)
        {
            var stocks = security.Elements(Ech + "stock").ToList();
            var payments = security.Elements(Ech + "payment").ToList();
            var taxValue = security.Element(Ech + "taxValue");

            string title = $"{Attr(security, "positionId")}  {_strings.GetItemName(Attr(security, "securityName"))}";
            string details = _strings["Securities_Details", Attr(security, "isin"), Attr(security, "country"),
                Attr(security, "currency"), _strings.GetCategoryName(Attr(security, "securityCategory"))];
            var table = CreateTable(SecurityColumns, title, details);

            // ISO dates sort chronologically as text
            var rows = stocks
                .Select(s => (Date: Attr(s, "referenceDate"), Cells: GetStockCells(s)))
                .Concat(payments.Select(p => (Date: Attr(p, "paymentDate"), Cells: GetPaymentCells(p))))
                .OrderBy(r => r.Date, StringComparer.Ordinal)
                .Select(r => r.Cells)
                .ToList();

            // Statements of other institutions may already contain the balance at the start
            bool hasItems = rows.Count > 0 || taxValue != null;
            if (hasItems && stocks.All(IsMutation))
            {
                AddRow(table, SecurityColumns, GetStartingCells(security, stocks, taxValue, periodFrom, startingValue));
            }

            foreach (var row in rows)
            {
                AddRow(table, SecurityColumns, row);
            }

            if (payments.Count > 1)
            {
                AddRow(table, SecurityColumns,
                [
                    "", _strings["Item_TotalPayments"], "", "", "", "", "",
                    SumAmounts(payments, "grossRevenueA"),
                    SumAmounts(payments, "grossRevenueB"),
                    SumAmounts(payments, "withHoldingTaxClaim"),
                    SumAmounts(payments, "additionalWithHoldingTaxUSA")
                ], bold: true);
            }

            if (taxValue != null)
            {
                AddRow(table, SecurityColumns,
                [
                    Attr(taxValue, "referenceDate"), _strings["Item_YearEndValue"], Number(taxValue, "quantity"),
                    Attr(taxValue, "balanceCurrency"), Price(taxValue, "unitPrice"), "",
                    Amount(taxValue, "value"), "", "", "", ""
                ]);
            }

            if (!hasItems)
            {
                table.AddCell(CreateCell(_strings["Securities_NoTransactions"], _font, isNumber: false, colspan: SecurityColumns.Length));
            }

            AddTable(table);
        }

        private string[] GetStartingCells(XElement security, List<XElement> stocks, XElement? taxValue,
            string periodFrom, StartingValue? startingValue)
        {
            string quantity = _strings["NotAvailable"];
            string unitPrice = _strings["NotAvailable"];
            string value = _strings["NotAvailable"];

            if (startingValue != null)
            {
                quantity = FormatNumber(startingValue.Quantity);
                unitPrice = FormatPrice(startingValue.UnitPrice);
                value = FormatAmount(startingValue.ValueChf);
            }
            else if (taxValue != null && Attr(security, "securityName") != EchStatementBuilder.CashSecurityName)
            {
                decimal startingQuantity = GetDecimal(taxValue, "quantity") - stocks.Sum(GetQuantityChange);
                quantity = FormatNumber(startingQuantity);
                if (startingQuantity == 0)
                {
                    unitPrice = "";
                    value = FormatAmount(0);
                }
            }

            return [periodFrom, _strings["Item_StartingValue"], quantity, Attr(security, "currency"), unitPrice, "", value, "", "", "", ""];
        }

        private static bool IsMutation(XElement stock) => stock.Attribute("mutation")?.Value is "1" or "true";

        private static decimal GetQuantityChange(XElement stock)
        {
            // Older versions of this tool wrote sales with a positive quantity, only the name tells them apart
            decimal quantity = GetDecimal(stock, "quantity");
            return stock.Attribute("name")?.Value == "Verkauf" ? -Math.Abs(quantity) : quantity;
        }

        private string[] GetStockCells(XElement stock) =>
        [
            Attr(stock, "referenceDate"), _strings.GetItemName(Attr(stock, "name")), Number(stock, "quantity"),
            Attr(stock, "balanceCurrency"), Price(stock, "unitPrice"), Amount(stock, "value"),
            "", "", "", "", ""
        ];

        private string[] GetPaymentCells(XElement payment)
        {
            string name = _strings.GetItemName(Attr(payment, "name"));
            string? exDate = payment.Attribute("exDate")?.Value;

            // Without an exchange rate, the amount is only the gross revenue in CHF again
            bool hasOriginalAmount = payment.Attribute("exchangeRate") != null;

            return
            [
                Attr(payment, "paymentDate"),
                string.IsNullOrEmpty(exDate) ? name : _strings["Item_WithExDate", name, exDate],
                "", hasOriginalAmount ? Attr(payment, "amountCurrency") : "", "",
                hasOriginalAmount ? Amount(payment, "amount") : "", "",
                Amount(payment, "grossRevenueA"), Amount(payment, "grossRevenueB"),
                Amount(payment, "withHoldingTaxClaim"), Amount(payment, "additionalWithHoldingTaxUSA")
            ];
        }

        private void AddTotals(XElement root)
        {
            // Use the totals of the statement instead of adding up the rows, so that the table
            // always agrees with the summary page and the embedded XML
            var list = root.Element(Ech + "listOfSecurities");
            if (list == null) return;

            var table = CreateTable(SecurityColumns, _strings["Securities_Total"]);
            AddRow(table, SecurityColumns,
            [
                "", _strings["Total"], "", "", "", "",
                Amount(list, "totalTaxValue"),
                Amount(list, "totalGrossRevenueA"), Amount(list, "totalGrossRevenueB"),
                Amount(list, "totalWithHoldingTaxClaim"), Amount(list, "totalAdditionalWithHoldingTaxUSA")
            ], bold: true);
            AddTable(table);
        }

        private void AddOtherTransactions(IReadOnlyList<OtherTransaction>? transactions)
        {
            if (transactions == null)
            {
                AddNote(_strings["Other_Unknown"]);
                return;
            }

            if (transactions.Count == 0) return;

            // Keep them clearly apart from the tax data
            _document.Add(new AreaBreak(AreaBreakType.NEXT_PAGE));
            AddHeading(_strings["Other_Heading"]);
            AddNote(_strings["Other_Note"]);

            foreach (var group in transactions.GroupBy(t => t.Category).OrderBy(g => g.Key))
            {
                AddOtherTransactionTable(_strings[$"Other_{group.Key}"], group.OrderBy(t => t.Date).ToList());
            }
        }

        private void AddOtherTransactionTable(string title, List<OtherTransaction> transactions)
        {
            bool isTradeTable = transactions.Any(t => t.Quantity.HasValue);
            var columns = isTradeTable ? TradeColumns : CashColumns;
            var table = CreateTable(columns, title);

            foreach (var t in transactions)
            {
                string date = t.Date == DateTime.MinValue ? EMPTY : t.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string amountChf = t.AmountChf.HasValue ? FormatAmount(t.AmountChf.Value) : _strings["NotAvailable"];

                AddRow(table, columns, isTradeTable
                    ?
                    [
                        date, OrEmpty(t.Description), OrEmpty(t.Identifier), FormatNumber(t.Quantity ?? 0),
                        FormatPrice(t.UnitPrice ?? 0), OrEmpty(t.Currency), FormatAmount(t.Amount), amountChf
                    ]
                    :
                    [
                        date, OrEmpty(t.Description), OrEmpty(t.Identifier), OrEmpty(t.Currency),
                        FormatAmount(t.Amount), amountChf
                    ]);
            }

            var total = new string[columns.Length];
            Array.Fill(total, "");
            total[1] = transactions.All(t => t.AmountChf.HasValue) ? _strings["Total"] : _strings["Other_TotalIncomplete"];
            total[^1] = FormatAmount(transactions.Sum(t => t.AmountChf ?? 0));
            AddRow(table, columns, total, bold: true);

            AddTable(table);
        }

        private void AddHeading(string text)
        {
            _document.Add(new Paragraph(text)
                .SetFont(_boldFont)
                .SetFontSize(HEADING_FONT_SIZE)
                .SetMarginTop(0)
                .SetMarginBottom(6)
                .SetKeepWithNext(true));
        }

        private void AddNote(string text)
        {
            _document.Add(new Paragraph(text)
                .SetFont(_font)
                .SetFontSize(FONT_SIZE + 1)
                .SetMarginTop(0)
                .SetMarginBottom(8));
        }

        private Table CreateTable((string NameKey, float Width, bool IsNumber)[] columns, string title, string? details = null)
        {
            var table = new Table(UnitValue.CreatePercentArray(columns.Select(c => c.Width).ToArray()))
                .UseAllAvailableWidth()
                .SetFixedLayout()
                .SetFont(_font)
                .SetFontSize(FONT_SIZE)
                .SetMarginBottom(12);

            // Header cells are repeated on every page the table spans
            var titleParagraph = new Paragraph()
                .SetMultipliedLeading(1.1f)
                .Add(new Text(title).SetFont(_boldFont).SetFontSize(FONT_SIZE + 1));
            if (details != null)
            {
                titleParagraph.Add($"\n{details}");
            }
            table.AddHeaderCell(new Cell(1, columns.Length)
                .Add(titleParagraph)
                .SetBackgroundColor(HeaderColor)
                .SetBorder(Border.NO_BORDER));

            foreach (var column in columns)
            {
                table.AddHeaderCell(CreateColumnCell(column, _strings[column.NameKey], _boldFont)
                    .SetVerticalAlignment(VerticalAlignment.BOTTOM)
                    .SetBackgroundColor(ColumnHeaderColor));
            }

            return table;
        }

        private void AddRow(Table table, (string NameKey, float Width, bool IsNumber)[] columns, string[] values, bool bold = false)
        {
            for (int i = 0; i < columns.Length; i++)
            {
                table.AddCell(CreateColumnCell(columns[i], values[i], bold ? _boldFont : _font));
            }
        }

        private static Cell CreateColumnCell((string NameKey, float Width, bool IsNumber) column, string text, PdfFont font)
        {
            var cell = CreateCell(text, font, column.IsNumber);
            return column.NameKey == "Column_Currency" ? cell.SetPaddingLeft(CURRENCY_PADDING_LEFT) : cell;
        }

        private static Cell CreateCell(string text, PdfFont font, bool isNumber, int colspan = 1) =>
            new Cell(1, colspan)
                .Add(new Paragraph(text).SetMultipliedLeading(1.1f))
                .SetFont(font)
                .SetTextAlignment(isNumber ? TextAlignment.RIGHT : TextAlignment.LEFT)
                .SetKeepTogether(true)
                .SetBorder(Border.NO_BORDER)
                .SetBorderBottom(RowBorder);

        private void AddTable(Table table)
        {
            table.SetKeepTogether(table.GetNumberOfRows() <= MAX_ROWS_KEPT_TOGETHER);
            _document.Add(table);
        }

        private static string Attr(XElement element, string name) => OrEmpty(element.Attribute(name)?.Value);

        private static string OrEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? EMPTY : value;

        private static decimal GetDecimal(XElement element, string name) =>
            DataHelper.ParseDecimal(element.Attribute(name)?.Value);

        private static string Number(XElement element, string name) => FormatNumber(GetDecimal(element, name));

        private static string Price(XElement element, string name) => FormatPrice(GetDecimal(element, name));

        private static string Amount(XElement element, string name) => FormatAmount(GetDecimal(element, name));

        private static string SumAmounts(IEnumerable<XElement> elements, string name) =>
            FormatAmount(elements.Sum(e => GetDecimal(e, name)));

        internal static string FormatAmount(decimal value) =>
            Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("N2", SwissFormat);

        private static string FormatNumber(decimal value) => value.ToString("#,##0.######", SwissFormat);

        private static string FormatPrice(decimal value) => value.ToString("#,##0.00####", SwissFormat);
    }
}
