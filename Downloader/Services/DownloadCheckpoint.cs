using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UniversalDownloader.Services
{
    public class SegmentCheckpoint
    {
        public int WorkerId { get; set; }
        public long StartOffset { get; set; }
        public long CurrentOffset { get; set; }
        public long EndOffset { get; set; }
        public bool IsCompleted { get; set; }
    }

    /// <summary>
    /// Checkpoint state metadata saved to disk alongside .udpart files
    /// to allow resilient pause and resume across network drops or app restarts.
    /// </summary>
    public class DownloadCheckpoint
    {
        public string Url { get; set; } = "";
        public long TotalLength { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public List<SegmentCheckpoint> Segments { get; set; } = new();

        public static string GetMetaPath(string destinationFilePath)
        {
            return destinationFilePath + ".udpart.meta";
        }

        public void Save(string metaPath)
        {
            try
            {
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                string tempMeta = metaPath + ".tmp";
                File.WriteAllText(tempMeta, json);
                File.Move(tempMeta, metaPath, overwrite: true);
            }
            catch { }
        }

        public static DownloadCheckpoint? Load(string metaPath)
        {
            try
            {
                if (!File.Exists(metaPath)) return null;
                string json = File.ReadAllText(metaPath);
                return JsonSerializer.Deserialize<DownloadCheckpoint>(json);
            }
            catch
            {
                return null;
            }
        }

        public static void Delete(string metaPath)
        {
            try
            {
                if (File.Exists(metaPath))
                    File.Delete(metaPath);
            }
            catch { }
        }
    }
}
