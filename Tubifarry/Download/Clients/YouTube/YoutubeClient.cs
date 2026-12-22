using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Localization;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RemotePathMappings;
using Requests;
using Tubifarry.Core.FFmpeg;
using Tubifarry.Core.Records;
using Tubifarry.Core.Utilities;

namespace Tubifarry.Download.Clients.YouTube
{
    public class YoutubeClient : DownloadClientBase<YoutubeProviderSettings>
    {
        private readonly IYoutubeDownloadManager _dlManager;
        private readonly INamingConfigService _naminService;
        private readonly IFFmpegInstallation _ffmpegInstallation;

        public YoutubeClient(IYoutubeDownloadManager dlManager, IConfigService configService, IDiskProvider diskProvider, INamingConfigService namingConfigService, IRemotePathMappingService remotePathMappingService, ILocalizationService localizationService, IFFmpegInstallation ffmpegInstallation, Logger logger) : base(configService, diskProvider, remotePathMappingService, localizationService, logger)
        {
            _dlManager = dlManager;
            _naminService = namingConfigService;
            _ffmpegInstallation = ffmpegInstallation;
            RequestHandler.MainRequestHandlers[1].MaxParallelism = 1;
        }

        public override string Name => "Youtube";

        public override string Protocol => nameof(YoutubeDownloadProtocol);

        public new YoutubeProviderSettings Settings => base.Settings;

        public override Task<string> Download(RemoteAlbum remoteAlbum, IIndexer indexer) => _dlManager.Download(remoteAlbum, indexer, _naminService.GetConfig(), this);

        public override IEnumerable<DownloadClientItem> GetItems() => _dlManager.GetItems();

        public override void RemoveItem(DownloadClientItem item, bool deleteData)
        {
            // Stop the download first, so running tracks can't write new files after the folder is deleted.
            _dlManager.RemoveItem(item);
            if (deleteData)
                DeleteItemData(item);
        }

        public override DownloadClientInfo GetStatus() => new()
        {
            IsLocalhost = false,
            OutputRootFolders = [new OsPath(Settings.DownloadPath)]
        };

        protected override void Test(List<ValidationFailure> failures)
        {
            try
            {
                TrustedSessionHelper.ValidateAuthenticationSettingsAsync(Settings.TrustedSessionGeneratorUrl, Settings.CookiePath).GetAwaiter().GetResult();
                SessionTokens session = TrustedSessionHelper.GetTrustedSessionTokensAsync(Settings.TrustedSessionGeneratorUrl, true).GetAwaiter().GetResult();
                if (!session.IsValid && !session.IsEmpty)
                    failures.Add(new ValidationFailure("TrustedSessionGeneratorUrl", "Failed to retrieve valid tokens from the session generator service"));
            }
            catch (Exception ex)
            {
                failures.Add(new ValidationFailure("TrustedSessionGeneratorUrl", $"Failed to valiate session generator service: {ex.Message}"));
            }

            failures.AddIfNotNull(TestFFmpeg());
        }

        public ValidationFailure TestFFmpeg()
        {
            bool opusPossible = Settings.PreferredFormat != (int)PreferredStreamFormat.AAC;
            if ((opusPossible || Settings.UseSponsorBlock) && !_ffmpegInstallation.IsInstalled())
                return new ValidationFailure(opusPossible ? "PreferredFormat" : "UseSponsorBlock", "FFmpeg is not available. Set up and test the 'FFmpeg' provider in the Metadata settings to download it. Without FFmpeg only AAC can be downloaded and SponsorBlock must be disabled.");

            return null!;
        }
    }
}