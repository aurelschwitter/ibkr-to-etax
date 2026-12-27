using System.Globalization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IbkrToEtax
{
    /// <summary>
    /// Localized texts of the PDF. The texts are in Resources/PdfStrings.resx (English) and
    /// Resources/PdfStrings.{language}.resx. To add a language, add its file and list it in
    /// <see cref="SupportedLanguages"/>.
    /// </summary>
    public class PdfStrings
    {
        public const string DefaultLanguage = "en";

        public static readonly IReadOnlyList<string> SupportedLanguages = ["en", "de"];

        private static readonly IStringLocalizer Localizer = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions()), NullLoggerFactory.Instance).Create(typeof(PdfStrings));

        private readonly CultureInfo _culture;

        public PdfStrings(string language)
        {
            if (!IsSupported(language))
            {
                throw new ArgumentException($"Unsupported language '{language}', expected one of: {string.Join(", ", SupportedLanguages)}", nameof(language));
            }
            _culture = CultureInfo.GetCultureInfo(language.ToLowerInvariant());
        }

        public static bool IsSupported(string language) => SupportedLanguages.Contains(language, StringComparer.OrdinalIgnoreCase);

        public string this[string key, params object[] arguments]
        {
            get
            {
                // The localizer always uses the current UI culture, do not change it for the caller
                var previousCulture = CultureInfo.CurrentUICulture;
                try
                {
                    CultureInfo.CurrentUICulture = _culture;
                    var text = arguments.Length == 0 ? Localizer[key] : Localizer[key, arguments];
                    return text.ResourceNotFound
                        ? throw new KeyNotFoundException($"Missing PDF text '{key}'")
                        : text.Value;
                }
                finally
                {
                    CultureInfo.CurrentUICulture = previousCulture;
                }
            }
        }

        /// <summary>
        /// Translates the names that EchStatementBuilder writes to the XML. Names from other sources are kept.
        /// </summary>
        public string GetItemName(string xmlName) => xmlName switch
        {
            "Kauf" => this["Item_Buy"],
            "Verkauf" => this["Item_Sell"],
            "Dividendenzahlung" => this["Item_Dividend"],
            "Zinszahlung" => this["Item_Interest"],
            EchStatementBuilder.CashSecurityName => this["Item_CashBalance"],
            _ => xmlName
        };

        public string GetCategoryName(string securityCategory) => securityCategory switch
        {
            "SHARE" => this["Category_Share"],
            "OTHER" => this["Category_Other"],
            "BOND" => this["Category_Bond"],
            "OPTION" => this["Category_Option"],
            _ => securityCategory
        };
    }
}
