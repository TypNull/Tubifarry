using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Parser;
using NzbDrone.Core.ThingiProvider;
using Tubifarry.Core.Records;
using Tubifarry.Core.Replacements;
using Tubifarry.Core.Telemetry;
using Tubifarry.Core.Utilities;
using Tubifarry.Download.Clients.YouTube;

namespace Tubifarry.Indexers.YouTube
{
    internal class YouTubeIndexer : ExtendedHttpIndexerBase<YouTubeIndexerSettings, LazyIndexerPageableRequest>
    {
        public override string Name => "Youtube";
        public override string Protocol => nameof(YoutubeDownloadProtocol);
        public override bool SupportsRss => false;
        public override bool SupportsSearch => true;
        public override int PageSize => 50;

        public new YouTubeIndexerSettings Settings => base.Settings;

        public override TimeSpan RateLimit => TimeSpan.FromSeconds(2);

        private readonly YouTubeRequestGenerator _requestGenerator;
        private readonly YouTubeParser _parser;
        private readonly Lazy<IDownloadClientFactory> _downloadClientFactory;

        public override ProviderMessage Message => new(
            "YouTube frequently blocks downloads to prevent unauthorized access. To confirm you're not a bot, you may need to provide additional verification. " +
            "This issue can often be partially resolved by using a `cookies.txt` file containing your login tokens. " +
            "Ensure the file is properly formatted and includes valid session data to bypass restrictions. " +
            "Note: YouTube does not always provide the best metadata for tracks, so you may need to manually verify or update track information.",
            ProviderMessageType.Warning
        );

        public YouTubeIndexer(IHttpClient httpClient,
            IIndexerStatusService indexerStatusService,
            IConfigService configService,
            IParsingService parsingService,
            ISentryHelper sentry,
            Lazy<IDownloadClientFactory> downloadClientFactory,
            Logger logger)
            : base(httpClient, indexerStatusService, configService, parsingService, sentry, logger)
        {
            _downloadClientFactory = downloadClientFactory;
            _parser = new(this);
            _requestGenerator = new(this);
        }

        protected override async Task Test(List<ValidationFailure> failures)
        {
            try
            {
                await TrustedSessionHelper.ValidateAuthenticationSettingsAsync(Settings.TrustedSessionGeneratorUrl, Settings.CookiePath);
                SessionTokens session = await TrustedSessionHelper.GetTrustedSessionTokensAsync(Settings.TrustedSessionGeneratorUrl, true);
                if (!session.IsValid && !session.IsEmpty)
                    failures.Add(new ValidationFailure("TrustedSessionGeneratorUrl", "Failed to retrieve valid tokens from the session generator service"));
            }
            catch (Exception ex)
            {
                failures.Add(new ValidationFailure("TrustedSessionGeneratorUrl", $"Failed to valiate session generator service: {ex.Message}"));
            }
        }

        /// <summary>
        /// The "Preferred Format" of the enabled YouTube download client, so search results are labelled with the format
        /// that will actually be downloaded. Falls back to Highest Quality if no YouTube download client is set up.
        /// </summary>
        internal PreferredStreamFormat GetPreferredFormat()
        {
            try
            {
                return _downloadClientFactory.Value.All()
                    .Where(definition => definition.Enable && definition.Settings is YoutubeProviderSettings)
                    .Select(definition => (PreferredStreamFormat)((YoutubeProviderSettings)definition.Settings).PreferredFormat)
                    .FirstOrDefault(PreferredStreamFormat.HighestQuality);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Could not read the YouTube download client's preferred format");
                return PreferredStreamFormat.HighestQuality;
            }
        }

        public override IIndexerRequestGenerator<LazyIndexerPageableRequest> GetExtendedRequestGenerator() => _requestGenerator;

        public override IParseIndexerResponse GetParser() => _parser;
    }
}
