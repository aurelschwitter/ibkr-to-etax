using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using Microsoft.Extensions.Logging;
using ZXing;
using ZXing.Common;
using ZXing.SkiaSharp;
using iText.Kernel.Pdf;
using iText.Layout;
using iText.Layout.Element;
using iText.IO.Image;
using iText.Kernel.Geom;
using iText.Kernel.Font;
using iText.IO.Font.Constants;
using SkiaSharp;
using SharpCompress.Compressors.Deflate;
using ZXing.PDF417;
using ZXing.PDF417.Internal;

namespace IbkrToEtax
{
    public class PdfBarcodeGenerator
    {
        // eCH-0196 Technische Wegleitung requirements:
        // [MUSS] DEFLATE compression for XML data (zlib format)
        // [MUSS] Macro PDF417 (Structured Append): macro file name = taxStatement id,
        //        macro file ID = 4 random codewords, delivered as separate metadata attributes
        // [MUSS] EC-Level 4 (ISO/IEC 24728:2006)
        // [MUSS] 6 blocks, 13 columns, 35 rows per barcode (including last segment)
        // [MUSS] Element size: width 0.04-0.042 cm, height 0.08 cm
        // [MUSS] Image dimensions: 290 x 35 pixels → 12.18 cm x 2.8 cm
        // [MUSS] Print scaling: 97% → actual size = dimensions / 0.97
        // [MUSS] Margins: Top 5cm, Left/Right/Bottom 2cm
        // [MUSS] Spacing: min 1cm between segments (larger between 3-4 for fold)

        // 13 cols x 35 rows at EC level 4 leaves 423 data codewords; the Macro PDF417
        // control block (segment index, file ID, file name, segment count, terminator)
        // costs ~30 of them, so at most 469 payload bytes fit. 460 keeps a small margin.
        private const int MAX_PDF417_SIZE = 460;

        // PDF417 specifications as per eCH-0270
        private const int PDF417_COLUMNS = 13;
        private const int PDF417_ROWS = 35; // Must be 35 for ALL segments including the last
        private const PDF417ErrorCorrectionLevel PDF417_ERROR_CORRECTION = PDF417ErrorCorrectionLevel.L4; // EC-Level 4

        // Image dimensions per eCH-0270
        // Generate at high resolution, width stays same but height 1.5x
        private const int PDF417_IMAGE_WIDTH_PIXELS = 290;
        private const int PDF417_IMAGE_HEIGHT_PIXELS = 35;

        // Physical dimensions - TARGET size in PDF
        private const double ELEMENT_WIDTH_CM = 0.042; // 0.04-0.042 cm
        private const double ELEMENT_HEIGHT_CM = 0.08;
        private const double PDF417_TARGET_WIDTH_CM = PDF417_IMAGE_WIDTH_PIXELS * ELEMENT_WIDTH_CM; // Original width
        private const double PDF417_TARGET_HEIGHT_CM = PDF417_IMAGE_HEIGHT_PIXELS * ELEMENT_HEIGHT_CM; // Original height

        // Convert cm to points (1 inch = 2.54 cm = 72 points)
        private const double CM_TO_POINTS = 72.0 / 2.54;
        private const float PDF417_WIDTH_POINTS = (float)(PDF417_TARGET_WIDTH_CM * CM_TO_POINTS);
        private const float PDF417_HEIGHT_POINTS = (float)(PDF417_TARGET_HEIGHT_CM * CM_TO_POINTS);

        // Margins per eCH-0270 (landscape)
        private const float MARGIN_TOP_CM = 5.0f;
        private const float MARGIN_LEFT_CM = 2.0f;
        private const float MARGIN_RIGHT_CM = 3.0f;
        private const float MARGIN_BOTTOM_CM = 2.0f;

        // Spacing per eCH-0270
        private const float SPACING_SEGMENTS_CM = 1.0f; // Minimum 1cm between segments
        private const float ADDITIONAL_SPACING_FOLD_CM = 1f; // Larger spacing between segments 3-4 (fold line)
        private const float EXCLUSION_ZONE_CM = 1.0f; // 1cm exclusion zone around barcodes


        // 1D CODE128C barcode specifications
        private const string FORM_NUMBER_SUMMARY = "197"; // Summary pages (no eCH-0196 data)
        private const string FORM_NUMBER_DATA = "196"; // Data pages (with eCH-0196 XML)
        private const string VERSION_NUMBER = "22"; // eCH-0196 version 2.2
        private const string ORGANIZATION_NUMBER = "00000"; // 5-digit clearing number (placeholder)
        private const int BARCODE_HEIGHT_MM = 7;
        private const int BARCODE_WIDTH_MM = 38;
        private const int BARCODE_MARGIN_MM = 5;
        private const int BARCODE_TOP_MARGIN_MM = 10;

        // Margins of the item table pages. The left margin keeps the tables clear of the
        // CODE128C barcode at the left edge and its 5 mm exclusion zone.
        private const float ITEMS_MARGIN_LEFT_CM = 2.5f;
        private const float ITEMS_MARGIN_CM = 1.5f;

        private const string REPOSITORY_URL = "https://github.com/aurelschwitter/ibkr-to-etax";

        public static void GeneratePdfWithBarcodes(string xmlFilePath, string outputPdfPath, ILogger? logger = null, IReadOnlyList<OtherTransaction>? otherTransactions = null, IReadOnlyDictionary<int, StartingValue>? startingValues = null, string language = PdfStrings.DefaultLanguage)
        {
            logger?.LogInformation("Generating PDF with PDF417 barcodes (eCH-0196 format) from {XmlFilePath}...", xmlFilePath);

            // Read and compress XML content using zlib/DEFLATE
            string xmlContent = File.ReadAllText(xmlFilePath, Encoding.UTF8);
            byte[] compressedData = CompressData(Encoding.UTF8.GetBytes(xmlContent));
            logger?.LogInformation("Compressed XML from {OriginalSize} to {CompressedSize} bytes (zlib/DEFLATE)", xmlContent.Length, compressedData.Length);

            // Macro PDF417 metadata per eCH-0196 Technische Wegleitung:
            // file name = taxStatement id, file ID = 4 codewords
            string statementId = ExtractStatementId(xmlContent);
            string macroFileId = DeriveMacroFileId(compressedData);

            // Split into chunks
            var chunks = SplitIntoChunks(compressedData);
            logger?.LogInformation("Split into {ChunkCount} PDF417 barcode segment(s)", chunks.Count);
            logger?.LogInformation("Macro file name (statement ID): {StatementId}, file ID: {MacroFileId}", statementId, macroFileId);

            // Generate Macro PDF417 (Structured Append) segments
            var barcodeImages = GeneratePdf417Codes(chunks, statementId, macroFileId);

            // Create PDF with summary page
            CreatePdf(outputPdfPath, barcodeImages, chunks.Count, macroFileId, xmlContent, otherTransactions, startingValues, new PdfStrings(language));

            logger?.LogInformation("✓ Generated PDF with PDF417 barcodes: {OutputPath}", outputPdfPath);
        }

        private static string ExtractStatementId(string xmlContent)
        {
            var doc = new XmlDocument();
            doc.LoadXml(xmlContent);
            string? id = doc.DocumentElement?.Attributes?["id"]?.Value;
            if (string.IsNullOrEmpty(id))
                throw new InvalidOperationException("taxStatement id attribute missing - required as Macro PDF417 file name");
            return id;
        }

        private static string DeriveMacroFileId(byte[] compressedData)
        {
            // 4 codewords derived from the payload hash, each mapped into 100-255 and
            // rendered as 3 decimal digits (the codeword format ZXing expects for FileId)
            byte[] hash = System.Security.Cryptography.SHA256.HashData(compressedData);
            var sb = new StringBuilder();
            for (int i = 0; i < 4; i++)
            {
                sb.Append((100 + hash[i] % 156).ToString("D3"));
            }
            return sb.ToString();
        }

        private static byte[] CompressData(byte[] data)
        {
            using var outputStream = new MemoryStream();
            using (var zlibStream = new ZlibStream(outputStream, SharpCompress.Compressors.CompressionMode.Compress, SharpCompress.Compressors.Deflate.CompressionLevel.BestCompression))
            {
                zlibStream.Write(data, 0, data.Length);
            }
            return outputStream.ToArray();
        }

        private static List<byte[]> SplitIntoChunks(byte[] data)
        {
            var chunks = new List<byte[]>();
            int offset = 0;

            while (offset < data.Length)
            {
                int chunkSize = Math.Min(MAX_PDF417_SIZE, data.Length - offset);

                // Store actual data size for the last chunk
                byte[] chunk = new byte[chunkSize];
                Array.Copy(data, offset, chunk, 0, chunkSize);
                chunks.Add(chunk);

                offset += chunkSize;
            }

            return chunks;
        }

        private static List<byte[]> GeneratePdf417Codes(List<byte[]> chunks, string statementId, string macroFileId)
        {
            var barcodeImages = new List<byte[]>();

            for (int i = 0; i < chunks.Count; i++)
            {
                // Macro PDF417 (Structured Append) control block: segment index, file ID,
                // file name (= taxStatement id) and segment count in every segment, plus the
                // terminator codeword in the last one. This is what lets the scanner identify
                // the segments and reassemble them in order - short chunks stay short, the
                // encoder fills the fixed 13x35 symbol with proper pad codewords.
                var macroMetadata = new PDF417MacroMetadata
                {
                    SegmentIndex = i,
                    SegmentCount = chunks.Count,
                    FileId = macroFileId,
                    FileName = statementId,
                    IsLastSegment = i == chunks.Count - 1,
                };

                var options = new ZXing.PDF417.PDF417EncodingOptions
                {
                    Height = PDF417_IMAGE_HEIGHT_PIXELS,
                    Width = PDF417_IMAGE_WIDTH_PIXELS,
                    Dimensions = new Dimensions(PDF417_COLUMNS, PDF417_COLUMNS, PDF417_ROWS, PDF417_ROWS),
                    Margin = 0, // No margin - the 1cm exclusion zone is handled in the PDF layout
                    ErrorCorrection = PDF417_ERROR_CORRECTION, // EC-Level 4
                    Compaction = Compaction.BYTE,
                    PureBarcode = true, // Ensure proper PDF417 rendering with start/stop patterns
                    NoPadding = false // Pad codewords fill the fixed 35 rows
                };
                options.Hints[EncodeHintType.PDF417_MACRO_META_DATA] = macroMetadata;

                var writer = new BarcodeWriter
                {
                    Format = BarcodeFormat.PDF_417,
                    Options = options,
                };

                // Encode raw binary data directly using Latin1 to preserve byte values
                string binaryString = Encoding.Latin1.GetString(chunks[i]);
                using var bitmap = writer.Write(binaryString);

                // The Wegleitung prescribes 290x35 px images: 1 px per module column and
                // 1 px per symbol row. ZXing renders each row several pixels tall, so
                // sample one line from the middle of each row band.
                using var specBitmap = DownsampleToSpecResolution(bitmap);

                // Convert SKBitmap to byte array (PNG)
                using var image = SKImage.FromBitmap(specBitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                barcodeImages.Add(data.ToArray());
            }

            return barcodeImages;
        }

        private static SKBitmap DownsampleToSpecResolution(SKBitmap bitmap)
        {
            int rowBandHeight = bitmap.Height / PDF417_ROWS;
            if (bitmap.Width != PDF417_IMAGE_WIDTH_PIXELS || rowBandHeight * PDF417_ROWS != bitmap.Height)
            {
                throw new InvalidOperationException(
                    $"Unexpected PDF417 matrix size {bitmap.Width}x{bitmap.Height}, expected {PDF417_IMAGE_WIDTH_PIXELS} wide with {PDF417_ROWS} uniform rows");
            }

            var result = new SKBitmap(PDF417_IMAGE_WIDTH_PIXELS, PDF417_ROWS);
            for (int y = 0; y < PDF417_ROWS; y++)
            {
                int sourceY = y * rowBandHeight + rowBandHeight / 2;
                for (int x = 0; x < PDF417_IMAGE_WIDTH_PIXELS; x++)
                {
                    result.SetPixel(x, y, bitmap.GetPixel(x, sourceY));
                }
            }
            return result;
        }

        private static byte[] GenerateCode128Barcode(int pageNumber, bool isDataPage, int orientation)
        {
            // Build 16-digit CODE128C barcode per eCH-0196 v2.2 Barcode Generierung Wegleitung:
            // 3 form number + 2 version + 5 organization + 3 page number
            // + 1 "2D-Barcode-Blatt" flag (1 = page carries PDF417 Structured Append, 0 = no)
            // + 1 orientation (0 = landscape) + 1 reading direction (2 = left/right edge, top to bottom)
            string formNumber = isDataPage ? FORM_NUMBER_DATA : FORM_NUMBER_SUMMARY;
            int twoDBarcode = isDataPage ? 1 : 0;
            int readingDirection = 2;
            string barcodeData = $"{formNumber}{VERSION_NUMBER}{ORGANIZATION_NUMBER}{pageNumber:D3}{twoDBarcode}{orientation}{readingDirection}";

            // Generate CODE128C barcode using ZXing
            var writer = new BarcodeWriter
            {
                Format = BarcodeFormat.CODE_128,
                Options = new EncodingOptions
                {
                    Height = BARCODE_HEIGHT_MM * 4, // Convert mm to pixels at 300 DPI
                    Width = BARCODE_WIDTH_MM,
                    Margin = 0,
                    PureBarcode = false, // Show text below barcode
                    GS1Format = false
                }
            };

            using var bitmap = writer.Write(barcodeData);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static void CreatePdf(string outputPath, List<byte[]> barcodeImages, int totalChunks, string macroFileId, string xmlContent, IReadOnlyList<OtherTransaction>? otherTransactions, IReadOnlyDictionary<int, StartingValue>? startingValues, PdfStrings strings)
        {
            using var writer = new PdfWriter(outputPath);
            using var pdf = new PdfDocument(writer);
            // Use landscape orientation (A4 rotated) per eCH-0270
            // No immediate flush: page numbers and barcodes are added to all pages at the end,
            // once the total number of pages is known
            using var document = new Document(pdf, PageSize.A4.Rotate(), false);

            const int barcodesPerPage = 6;
            int barcodePageCount = (int)Math.Ceiling(barcodeImages.Count / (double)barcodesPerPage);

            // Add summary page first
            pdf.AddNewPage();
            float pageWidth = PageSize.A4.Rotate().GetWidth();
            float pageHeight = PageSize.A4.Rotate().GetHeight();

            // Parse XML to extract summary information
            var xmlDoc = new System.Xml.XmlDocument();
            xmlDoc.LoadXml(xmlContent);
            var nsmgr = new System.Xml.XmlNamespaceManager(xmlDoc.NameTable);
            nsmgr.AddNamespace("ech", "http://www.ech.ch/xmlns/eCH-0196/2");

            // Extract key information from root element attributes
            var root = xmlDoc.SelectSingleNode("//ech:taxStatement", nsmgr);
            string taxPeriod = root?.Attributes?["taxPeriod"]?.Value ?? "N/A";
            string canton = root?.Attributes?["canton"]?.Value ?? "N/A";
            string periodFrom = root?.Attributes?["periodFrom"]?.Value ?? "N/A";
            string periodTo = root?.Attributes?["periodTo"]?.Value ?? "N/A";
            string totalTaxValue = root?.Attributes?["totalTaxValue"]?.Value ?? "0";
            string totalGrossRevenue = root?.Attributes?["totalGrossRevenueB"]?.Value ?? "0";
            string totalWithholdingTax = root?.Attributes?["totalWithHoldingTaxClaim"]?.Value ?? "0";

            // Client and institution information
            string clientNumber = xmlDoc.SelectSingleNode("//ech:client", nsmgr)?.Attributes?["clientNumber"]?.Value ?? "N/A";
            string institutionName = xmlDoc.SelectSingleNode("//ech:institution", nsmgr)?.Attributes?["name"]?.Value ?? "N/A";
            string depotNumber = xmlDoc.SelectSingleNode("//ech:depot", nsmgr)?.Attributes?["depotNumber"]?.Value ?? "N/A";

            int securityCount = xmlDoc.SelectNodes("//ech:security", nsmgr)?.Count ?? 0;
            int paymentCount = xmlDoc.SelectNodes("//ech:payment", nsmgr)?.Count ?? 0;
            int mutationCount = xmlDoc.SelectNodes("//ech:stock", nsmgr)?.Count ?? 0;

            // Add title
            var title = new Paragraph(strings["Summary_Title"])
                .SetFontSize(24)
                .SetTextAlignment(iText.Layout.Properties.TextAlignment.CENTER)
                .SetMarginTop(50);
            document.Add(title);

            // Create two-column layout using Table
            var table = new iText.Layout.Element.Table(2)
                .UseAllAvailableWidth()
                .SetMarginTop(30)
                .SetMarginLeft(60)
                .SetMarginRight(60);

            // Left column content
            var leftColumn = new Paragraph()
                .SetFontSize(12);

            leftColumn.Add(new Text($"{strings["Summary_TaxPeriod"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{strings["Summary_PeriodRange", taxPeriod, periodFrom, periodTo]}\n\n");

            leftColumn.Add(new Text($"{strings["Summary_Canton"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{canton}\n\n");

            leftColumn.Add(new Text($"{strings["Summary_ClientNumber"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{clientNumber}\n\n");

            leftColumn.Add(new Text($"{strings["Summary_Institution"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{institutionName}\n\n");

            leftColumn.Add(new Text($"{strings["Summary_DepotNumber"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{depotNumber}\n\n");

            leftColumn.Add(new Text($"{strings["Summary_Securities"]} ").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{securityCount}\n");
            leftColumn.Add(new Text($"{strings["Summary_Payments"]} ").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{paymentCount}\n");
            leftColumn.Add(new Text($"{strings["Summary_StockMutations"]} ").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            leftColumn.Add($"{mutationCount}\n");

            // Right column content
            var rightColumn = new Paragraph()
                .SetFontSize(12);

            rightColumn.Add(new Text($"{strings["Summary_TotalTaxValue"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            rightColumn.Add($"CHF {PdfItemTables.FormatAmount(DataHelper.ParseDecimal(totalTaxValue))}\n\n");

            rightColumn.Add(new Text($"{strings["Summary_TotalGrossRevenue"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            rightColumn.Add($"CHF {PdfItemTables.FormatAmount(DataHelper.ParseDecimal(totalGrossRevenue))}\n\n");

            rightColumn.Add(new Text($"{strings["Summary_TotalWithholdingTax"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            rightColumn.Add($"CHF {PdfItemTables.FormatAmount(DataHelper.ParseDecimal(totalWithholdingTax))}\n\n");

            // Add position breakdown by category
            var securities = xmlDoc.SelectNodes("//ech:security", nsmgr);
            if (securities != null && securities.Count > 0)
            {
                rightColumn.Add(new Text($"{strings["Summary_Positions"]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));

                decimal totalPositionValue = 0;
                var positionsByCategory = new Dictionary<string, (int count, decimal value)>
                {
                    ["SHARE"] = (0, 0),
                    ["OTHER"] = (0, 0),
                    ["BOND"] = (0, 0),
                    ["OPTION"] = (0, 0)
                };

                foreach (XmlNode security in securities)
                {
                    var taxValueNode = security.SelectSingleNode("ech:taxValue", nsmgr);
                    if (taxValueNode != null)
                    {
                        string category = security.Attributes?["securityCategory"]?.Value ?? "OTHER";
                        decimal value = DataHelper.ParseDecimal(taxValueNode.Attributes?["value"]?.Value);
                        totalPositionValue += value;

                        // Update category totals
                        if (positionsByCategory.ContainsKey(category))
                        {
                            var (count, catValue) = positionsByCategory[category];
                            positionsByCategory[category] = (count + 1, catValue + value);
                        }
                        else
                        {
                            positionsByCategory[category] = (1, value);
                        }
                    }
                }

                foreach (var kvp in positionsByCategory.OrderByDescending(x => x.Value.value))
                {
                    if (kvp.Value.count > 0)
                    {
                        string categoryName = strings.GetCategoryName(kvp.Key);
                        rightColumn.Add($"{strings["Summary_PositionLine", categoryName, kvp.Value.count, PdfItemTables.FormatAmount(kvp.Value.value)]}\n");
                    }
                }
                rightColumn.Add(new Text($"{strings["Summary_PositionTotal", PdfItemTables.FormatAmount(totalPositionValue)]}\n").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)));
            }

            // Add columns to table
            table.AddCell(new iText.Layout.Element.Cell().Add(leftColumn).SetBorder(iText.Layout.Borders.Border.NO_BORDER));
            table.AddCell(new iText.Layout.Element.Cell().Add(rightColumn).SetBorder(iText.Layout.Borders.Border.NO_BORDER));

            document.Add(table);

            // Add barcode info at the bottom
            var barcodeInfo = new Paragraph()
                .SetFontSize(9)
                .SetMarginTop(6) // leaves room for the disclaimer
                .SetMarginLeft(60);
            barcodeInfo.Add($"{strings["Summary_MacroFileId", macroFileId]}  |  ");
            barcodeInfo.Add($"{strings["Summary_BarcodeSegments", totalChunks]}  |  ");
            barcodeInfo.Add(strings["Summary_BarcodePages", barcodePageCount]);
            document.Add(barcodeInfo);

            // The address is written out, so that it can also be read on paper
            var repositoryLink = new Link(REPOSITORY_URL, iText.Kernel.Pdf.Action.PdfAction.CreateURI(REPOSITORY_URL));
            repositoryLink.SetFontColor(iText.Kernel.Colors.ColorConstants.BLUE).SetUnderline();
            repositoryLink.GetLinkAnnotation().SetBorder(new PdfArray(new float[] { 0, 0, 0 }));
            string[] disclaimer = strings["Disclaimer_Text"].Split("{0}");

            // Fixed at the bottom, so that it always stays on the summary page
            document.Add(new Paragraph()
                .SetFontSize(9)
                .SetMultipliedLeading(1.2f)
                .Add(new Text($"{strings["Disclaimer_Title"]} ").SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD)))
                .Add(disclaimer[0]).Add(repositoryLink).Add(disclaimer[1])
                .SetBorder(new iText.Layout.Borders.SolidBorder(1.5f))
                .SetPadding(6)
                .SetFixedPosition(1, 96, 48, pageWidth - 96 - 60));

            // Add tables with all individual items
            float itemsMargin = ITEMS_MARGIN_CM * (float)CM_TO_POINTS;
            document.SetMargins(itemsMargin, itemsMargin, itemsMargin, ITEMS_MARGIN_LEFT_CM * (float)CM_TO_POINTS);
            document.Add(new AreaBreak(iText.Layout.Properties.AreaBreakType.NEXT_PAGE));
            PdfItemTables.AddTo(document, strings, xmlContent, otherTransactions, startingValues);

            // The barcode pages always come last
            int firstBarcodePage = pdf.GetNumberOfPages() + 1;
            int totalPages = pdf.GetNumberOfPages() + barcodePageCount;

            // Add PDF417 barcode pages
            for (int pageIdx = 0; pageIdx < barcodePageCount; pageIdx++)
            {
                pdf.AddNewPage(); // Landscape orientation
                int currentPageNumber = firstBarcodePage + pageIdx;

                pageWidth = PageSize.A4.Rotate().GetWidth();
                pageHeight = PageSize.A4.Rotate().GetHeight();

                // eCH-0270 margins (landscape orientation)
                float marginRight = MARGIN_RIGHT_CM * (float)CM_TO_POINTS;

                // eCH-0270 spacing in points
                float spacingNormal = SPACING_SEGMENTS_CM * (float)CM_TO_POINTS;
                float spacingLarge = ADDITIONAL_SPACING_FOLD_CM * (float)CM_TO_POINTS;

                // Calculate available space for PDF417 barcodes
                // Layout: 3 columns × 2 rows, left to right
                // Segments: 1 2 3 (top row), 4 5 6 (bottom row)
                // Larger spacing between segments 3-4 (fold line)

                int segmentsOnThisPage = Math.Min(barcodesPerPage, barcodeImages.Count - pageIdx * barcodesPerPage);

                // Add PDF417 barcodes with precise eCH-0270 positioning
                // Barcodes are rotated 90° and placed in a single row from right to left
                for (int i = 0; i < segmentsOnThisPage; i++)
                {
                    int barcodeIdx = pageIdx * barcodesPerPage + i;
                    if (barcodeIdx >= barcodeImages.Count)
                        break;

                    var imageData = ImageDataFactory.Create(barcodeImages[barcodeIdx]);
                    var pdfImage = new iText.Layout.Element.Image(imageData);

                    // BEFORE rotation: swap dimensions because 90° rotation will swap them back
                    // We want visual result: width=12.18cm, height=4.2cm
                    // So before rotation set: width=4.2cm, height=12.18cm
                    pdfImage = pdfImage.ScaleAbsolute(PDF417_WIDTH_POINTS, PDF417_HEIGHT_POINTS);

                    // Rotate 90° clockwise
                    pdfImage = pdfImage.SetRotationAngle(3 * Math.PI / 2); // 90° in radians

                    // Position from RIGHT to LEFT in a single row
                    // X position: start from right edge, move left for each barcode
                    float spacing = i * spacingNormal;
                    // Add extra spacing after 3rd barcode for fold line
                    if (i >= 3) { spacing += spacingLarge; }
                    float xPosition = pageWidth - marginRight - (i + 1) * PDF417_HEIGHT_POINTS - spacing;

                    // Y position: ensure at least 5cm from top of barcode to page border
                    // The barcode extends upward by rotatedHeight from yPosition
                    float topMargin = MARGIN_TOP_CM * (float)CM_TO_POINTS; // 5cm minimum
                    float yPosition = pageHeight - topMargin;

                    pdfImage.SetFixedPosition(currentPageNumber, xPosition, yPosition);
                    document.Add(pdfImage);
                }
            }

            for (int pageNumber = 1; pageNumber <= totalPages; pageNumber++)
            {
                AddPageIdentification(document, strings, pageNumber, totalPages, isDataPage: pageNumber >= firstBarcodePage);
            }

            document.Close();

            Console.WriteLine($"✓ Generated PDF with PDF417 and CODE128C barcodes: {outputPath}");
            Console.WriteLine($"  Pages: {totalPages}");
            Console.WriteLine($"  Barcodes per page: {barcodesPerPage}");
            Console.WriteLine($"  Total barcodes: {barcodeImages.Count}");
            Console.WriteLine($"  Macro File ID: {macroFileId}");
            Console.WriteLine($"  Barcode dimensions: {PDF417_TARGET_WIDTH_CM:F2} × {PDF417_TARGET_HEIGHT_CM:F2} cm (scaled for 97% print)");
        }

        /// <summary>
        /// Adds the CODE128C barcode and the page number. The eCH-0196 Technische Wegleitung requires
        /// the barcode on every page, numbered consecutively across pages with and without 2D barcodes.
        /// </summary>
        private static void AddPageIdentification(Document document, PdfStrings strings, int pageNumber, int totalPages, bool isDataPage)
        {
            float pageWidth = PageSize.A4.Rotate().GetWidth();
            float pageHeight = PageSize.A4.Rotate().GetHeight();

            var code128 = new Image(ImageDataFactory.Create(GenerateCode128Barcode(pageNumber, isDataPage, 0)));
            float code128Width = BARCODE_WIDTH_MM / 10f * (float)CM_TO_POINTS;
            code128.ScaleToFit(code128Width, code128Width); // limited by the width, keeps the aspect ratio
            code128.SetRotationAngle(3 * Math.PI / 2); // Rotate 90° clockwise
            float code128X = 0.5f * (float)CM_TO_POINTS; // 5 mm from the left
            float code128Y = pageHeight - 1.0f * (float)CM_TO_POINTS; // 10 mm from the top
            code128.SetFixedPosition(pageNumber, code128X, code128Y);
            document.Add(code128);

            document.Add(new Paragraph(strings["PageNumber", pageNumber, totalPages])
                .SetFontSize(10)
                .SetFixedPosition(pageNumber, pageWidth - 100, 20, 80)
                .SetTextAlignment(iText.Layout.Properties.TextAlignment.RIGHT));
        }
    }
}
