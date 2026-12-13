using System.Text.RegularExpressions;
using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.ImportLists.Goodreads.Listopia
{
    public class GoodreadsListopiaSettingsValidator : AbstractValidator<GoodreadsListopiaSettings>
    {
        public GoodreadsListopiaSettingsValidator()
        {
            RuleFor(c => c.ListUrl)
                .NotEmpty()
                .Must(GoodreadsListopiaSettings.IsValidListUrl)
                .WithMessage("Must be a Goodreads Listopia URL such as https://www.goodreads.com/list/show/20917.Can_t_Wait_Science_Fiction_Fantasy_of_2013");

            RuleFor(c => c.MaxPages).GreaterThanOrEqualTo(0);
        }
    }

    public class GoodreadsListopiaSettings : IImportListSettings
    {
        private static readonly GoodreadsListopiaSettingsValidator Validator = new GoodreadsListopiaSettingsValidator();
        private static readonly Regex ListUrlRegex = new Regex(@"^https?://(www\.)?goodreads\.com/list/show/\d+[^\s]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public GoodreadsListopiaSettings()
        {
            BaseUrl = "https://www.goodreads.com";
            MaxPages = 5;
        }

        public string BaseUrl { get; set; }

        [FieldDefinition(0, Label = "List URL", Type = FieldType.Url, Placeholder = "https://www.goodreads.com/list/show/20917.Can_t_Wait_Science_Fiction_Fantasy_of_2013", HelpText = "Public Goodreads Listopia list (goodreads.com/list/show/...)")]
        public string ListUrl { get; set; }

        [FieldDefinition(1, Label = "Max Pages", Type = FieldType.Number, HelpText = "Maximum pages to fetch (100 books/page; 0 = all pages)")]
        public int MaxPages { get; set; }

        [FieldDefinition(2, Label = "Hardcover API Key", Type = FieldType.Password, Privacy = PrivacyLevel.ApiKey, HelpText = "Hardcover images only: personal Hardcover API key (hardcover.app > Settings > API) used to translate Goodreads books to Hardcover IDs. Leave blank to use the HARDCOVER_API_KEY environment variable. Ignored on Goodreads (softcover) images.")]
        public string HardcoverApiKey { get; set; }

        [FieldDefinition(3, Label = "Dry Run", Type = FieldType.Checkbox, Advanced = true, HelpText = "Log resolved Hardcover IDs without adding books/authors to Bookshelf")]
        public bool DryRun { get; set; }

        public static bool IsValidListUrl(string url)
        {
            return !string.IsNullOrWhiteSpace(url) && ListUrlRegex.IsMatch(url.Trim());
        }

        public NzbDroneValidationResult Validate()
        {
            return new NzbDroneValidationResult(Validator.Validate(this));
        }
    }
}
