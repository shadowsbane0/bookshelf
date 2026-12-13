using System.Collections.Generic;
using FluentValidation;
using NzbDrone.Core.Annotations;

namespace NzbDrone.Core.ImportLists.Goodreads
{
    public class GoodreadsBookshelfImportListSettingsValidator : GoodreadsSettingsBaseValidator<GoodreadsBookshelfImportListSettings>
    {
        public GoodreadsBookshelfImportListSettingsValidator()
        : base()
        {
            RuleFor(c => c.BookshelfIds).NotEmpty();
        }
    }

    public class GoodreadsBookshelfImportListSettings : GoodreadsSettingsBase<GoodreadsBookshelfImportListSettings>
    {
        public GoodreadsBookshelfImportListSettings()
        {
            BookshelfIds = new string[] { };
        }

        [FieldDefinition(1, Label = "Bookshelves", Type = FieldType.Bookshelf)]
        public IEnumerable<string> BookshelfIds { get; set; }

        [FieldDefinition(2, Label = "Hardcover API Key", Type = FieldType.Password, Privacy = PrivacyLevel.ApiKey, Advanced = false, HelpText = "Hardcover images only: personal Hardcover API key (hardcover.app > Settings > API) used to translate Goodreads books to Hardcover IDs. Leave blank to use the HARDCOVER_API_KEY environment variable. Ignored on Goodreads (softcover) images.")]
        public string HardcoverApiKey { get; set; }

        [FieldDefinition(3, Label = "Dry Run", Type = FieldType.Checkbox, Advanced = true, HelpText = "Log resolved Hardcover IDs without adding books/authors to Bookshelf")]
        public bool DryRun { get; set; }

        protected override AbstractValidator<GoodreadsBookshelfImportListSettings> Validator => new GoodreadsBookshelfImportListSettingsValidator();
    }
}
