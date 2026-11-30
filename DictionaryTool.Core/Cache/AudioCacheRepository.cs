using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DictionaryTool.Core.Cache
{
    /// <summary>
    /// Cache audio phát âm dạng file trên đĩa (không dùng SQLite — audio là dữ
    /// liệu nhị phân lớn, lưu file trực tiếp đơn giản và hiệu quả hơn nhét BLOB
    /// vào DB). Key cache = MD5 của URL, vì URL đã là định danh duy nhất cho mỗi
    /// bản ghi âm và không đổi giữa các lần tra cùng 1 từ.
    /// </summary>
    public class AudioCacheRepository : IAudioCacheRepository
    {
        private readonly string _cacheDirectory;
        private readonly HttpClient _httpClient;
        private static readonly SemaphoreSlim[] _stripedLocks = CreateStripedLocks(64);

        private static SemaphoreSlim[] CreateStripedLocks(int count)
        {
            var locks = new SemaphoreSlim[count];
            for (int i = 0; i < count; i++)
            {
                locks[i] = new SemaphoreSlim(1, 1);
            }
            return locks;
        }

        private static SemaphoreSlim GetLockForPath(string filePath)
        {
            var index = (StringComparer.OrdinalIgnoreCase.GetHashCode(filePath) & 0x7FFFFFFF) % _stripedLocks.Length;
            return _stripedLocks[index];
        }

        public AudioCacheRepository(HttpClient httpClient = null, string cacheDirectory = null)
        {
            _httpClient = httpClient ?? new HttpClient();
            _cacheDirectory = cacheDirectory ?? GetDefaultCacheDirectory();
            Directory.CreateDirectory(_cacheDirectory);
        }

        public static string GetDefaultCacheDirectory()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "DictionaryTool", "audio");
        }

        public async Task<byte[]> GetOrDownloadAsync(string audioUrl, CancellationToken ct = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(audioUrl) ||
                !Uri.TryCreate(audioUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                uri.IsLoopback)
            {
                throw new ArgumentException("Invalid or insecure audio URL.", nameof(audioUrl));
            }

            var filePath = GetCacheFilePath(audioUrl);
            var keyLock = GetLockForPath(filePath);
            await keyLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(filePath))
                {
                    var existing = await Task.Run(() => File.ReadAllBytes(filePath), ct).ConfigureAwait(false);
                    if (existing.Length > 0)
                    {
                        return existing;
                    }
                    try { File.Delete(filePath); } catch (IOException) { }
                }

                using (var response = await _httpClient.GetAsync(uri, ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data == null || data.Length == 0)
                    {
                        throw new InvalidOperationException("Downloaded audio is empty.");
                    }

                    var tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    await Task.Run(() =>
                    {
                        try
                        {
                            File.WriteAllBytes(tempPath, data);
                            if (!File.Exists(filePath))
                            {
                                try
                                {
                                    File.Move(tempPath, filePath);
                                }
                                catch (IOException) when (File.Exists(filePath))
                                {
                                    // Another process/thread already wrote the cache file.
                                }
                            }
                        }
                        finally
                        {
                            if (File.Exists(tempPath))
                            {
                                try { File.Delete(tempPath); } catch (IOException) { }
                            }
                        }
                    }, ct).ConfigureAwait(false);

                    return data;
                }
            }
            finally
            {
                keyLock.Release();
            }
        }

        private string GetCacheFilePath(string audioUrl)
        {
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(audioUrl));
                var hex = BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
                return Path.Combine(_cacheDirectory, hex + ".mp3");
            }
        }
    }
}
