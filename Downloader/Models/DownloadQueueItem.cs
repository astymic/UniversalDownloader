using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace UniversalDownloader.Models
{
    public enum QueueItemStatus
    {
        Queued,
        Downloading,
        Completed,
        Failed,
        Canceled
    }

    public class DownloadQueueItem : INotifyPropertyChanged
    {
        private string _id = Guid.NewGuid().ToString("N");
        private string _title = "Loading...";
        private string _url = string.Empty;
        private string _platform = "Media";
        private string _formatCode = "best";
        private bool _isAudioOnly;
        private string _audioFormat = "mp3";
        private double _progress;
        private string _statusText = "Queued";
        private QueueItemStatus _status = QueueItemStatus.Queued;
        private string? _errorMessage;
        private string _destinationFolder = string.Empty;
        private string? _downloadedFilePath;
        private bool _isTrimmingEnabled;
        private double _trimStartSeconds;
        private double _trimEndSeconds;

        public bool IsTrimmingEnabled
        {
            get => _isTrimmingEnabled;
            set { _isTrimmingEnabled = value; OnPropertyChanged(); }
        }

        public double TrimStartSeconds
        {
            get => _trimStartSeconds;
            set { _trimStartSeconds = value; OnPropertyChanged(); }
        }

        public double TrimEndSeconds
        {
            get => _trimEndSeconds;
            set { _trimEndSeconds = value; OnPropertyChanged(); }
        }

        public string Id
        {
            get => _id;
            set { _id = value; OnPropertyChanged(); }
        }

        public string Title
        {
            get => _title;
            set 
            { 
                string clean = value?.Replace("\r", " ").Replace("\n", " ").Trim() ?? "Loading...";
                if (string.IsNullOrWhiteSpace(clean)) clean = "Media Item";
                _title = clean; 
                OnPropertyChanged(); 
            }
        }

        public string Url
        {
            get => _url;
            set 
            { 
                _url = value; 
                OnPropertyChanged(); 
                UpdatePlatformFromUrl();
            }
        }

        public string Platform
        {
            get => _platform;
            set 
            { 
                _platform = value; 
                OnPropertyChanged(); 
                OnPropertyChanged(nameof(PlatformBadgeText));
                OnPropertyChanged(nameof(PlatformBadgeBg));
                OnPropertyChanged(nameof(PlatformBadgeFg));
            }
        }

        public string PlatformBadgeText => Platform switch
        {
            "Spotify" => "Spotify",
            "YouTube" => "YouTube",
            "TikTok" => "TikTok",
            "SoundCloud" => "SoundCloud",
            "Instagram" => "Instagram",
            "Google Drive" or "GoogleDrive" or "GDrive" => "DRIVE",
            _ => IsAudioOnly ? AudioFormat.ToUpper() : "VIDEO"
        };

        public string PlatformBadgeBg => Platform switch
        {
            "Spotify" => "#1DB954",
            "YouTube" => "#FF0000",
            "TikTok" => "#111115",
            "SoundCloud" => "#FF5500",
            "Instagram" => "#E1306C",
            "Google Drive" or "GoogleDrive" or "GDrive" => "#1E88E5",
            _ => "#8B5CF6"
        };

        public string PlatformBadgeFg => Platform switch
        {
            "TikTok" => "#00F2FE",
            _ => "#FFFFFF"
        };

        public string FormatCode
        {
            get => _formatCode;
            set { _formatCode = value; OnPropertyChanged(); }
        }

        public bool IsAudioOnly
        {
            get => _isAudioOnly;
            set { _isAudioOnly = value; OnPropertyChanged(); }
        }

        public string AudioFormat
        {
            get => _audioFormat;
            set { _audioFormat = value; OnPropertyChanged(); }
        }

        public double Progress
        {
            get => _progress;
            set 
            { 
                _progress = value; 
                OnPropertyChanged(); 
                OnPropertyChanged(nameof(PercentText));
            }
        }

        public string PercentText => $"{Math.Round(Progress)}%";

        public string StatusText
        {
            get => _statusText;
            set { _statusText = value; OnPropertyChanged(); }
        }

        public QueueItemStatus Status
        {
            get => _status;
            set 
            { 
                _status = value; 
                OnPropertyChanged(); 
                OnPropertyChanged(nameof(IsQueued));
                OnPropertyChanged(nameof(IsDownloading));
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(IsFailed));
                OnPropertyChanged(nameof(IsCanceled));
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(CanRetry));
            }
        }

        public bool IsQueued => Status == QueueItemStatus.Queued;
        public bool IsDownloading => Status == QueueItemStatus.Downloading;
        public bool IsCompleted => Status == QueueItemStatus.Completed;
        public bool IsFailed => Status == QueueItemStatus.Failed;
        public bool IsCanceled => Status == QueueItemStatus.Canceled;
        public bool CanCancel => Status == QueueItemStatus.Queued || Status == QueueItemStatus.Downloading;
        public bool CanRetry => Status == QueueItemStatus.Failed || Status == QueueItemStatus.Canceled;

        public string? ErrorMessage
        {
            get => _errorMessage;
            set { _errorMessage = value; OnPropertyChanged(); }
        }

        public string DestinationFolder
        {
            get => _destinationFolder;
            set { _destinationFolder = value; OnPropertyChanged(); }
        }

        public string? DownloadedFilePath
        {
            get => _downloadedFilePath;
            set { _downloadedFilePath = value; OnPropertyChanged(); }
        }

        private bool _downloadSubtitles;
        public bool DownloadSubtitles
        {
            get => _downloadSubtitles;
            set { _downloadSubtitles = value; OnPropertyChanged(); }
        }

        public System.Collections.Generic.List<SubtitleTrackInfo> SubtitleTracks { get; set; } = new();


        public string? GoogleDriveFileId { get; set; }
        public string? TargetFilePath { get; set; }
        public string? RelativePath { get; set; }
        public string? FileSizeString { get; set; }
        public string DisplayPathOrUrl => !string.IsNullOrEmpty(RelativePath) ? RelativePath : Url;

        /// <summary>
        /// Optional delegate that re-resolves a fresh download URL for this item.
        /// Set for Alloha/vkvideo.cloud items whose token-signed URLs expire within minutes.
        /// When present, the queue processor calls this before each download attempt
        /// (including Retry) instead of using the stale <see cref="Url"/>.
        /// </summary>
        public System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<string?>>? ResolveUrlAsync { get; set; }

        /// <summary>
        /// Timestamp when the download URL was resolved. Used to decide if re-resolution is needed.
        /// </summary>
        public DateTime ResolvedAt { get; set; } = DateTime.UtcNow;

        public void UpdatePlatformFromUrl()
        {
            if (string.IsNullOrWhiteSpace(_url)) return;
            string u = _url.ToLowerInvariant();
            if (u.Contains("spotify.com") || u.StartsWith("spotify:"))
            {
                Platform = "Spotify";
                IsAudioOnly = true;
            }
            else if (u.Contains("drive.google.com") || u.Contains("docs.google.com"))
            {
                Platform = "Google Drive";
            }
            else if (u.Contains("youtube.com") || u.Contains("youtu.be"))
            {
                Platform = "YouTube";
            }
            else if (u.Contains("tiktok.com"))
            {
                Platform = "TikTok";
            }
            else if (u.Contains("soundcloud.com"))
            {
                Platform = "SoundCloud";
                IsAudioOnly = true;
            }
            else if (u.Contains("instagram.com"))
            {
                Platform = "Instagram";
            }
            else
            {
                Platform = "Media";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
