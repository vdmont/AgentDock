using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AgentDock_App;

/// <summary>
/// Agent 图标加载器：把注册信息里的 IconUrl（http/https/file）加载成 ImageSource，
/// 带磁盘缓存与进程内去重；失败时返回 null，调用方回退到字母头像。
/// </summary>
public static class AgentIconCache
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly Dictionary<string, ImageSource> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static string CacheDirectory
    {
        get
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentDock", "icons");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public static async Task<ImageSource?> GetAsync(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl))
        {
            return null;
        }

        lock (MemoryCache)
        {
            if (MemoryCache.TryGetValue(iconUrl, out var cached))
            {
                return cached;
            }
        }

        await Gate.WaitAsync();
        try
        {
            lock (MemoryCache)
            {
                if (MemoryCache.TryGetValue(iconUrl, out var cached))
                {
                    return cached;
                }
            }

            var localFile = await EnsureLocalFileAsync(iconUrl);
            if (localFile is null)
            {
                return null;
            }

            ImageSource? source = null;
            try
            {
                var bitmap = new BitmapImage();
                using var stream = File.OpenRead(localFile);
                await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
                source = bitmap;
            }
            catch (Exception)
            {
                try
                {
                    source = new SvgImageSource(new Uri(localFile));
                }
                catch (Exception)
                {
                    source = null;
                }
            }

            if (source is not null)
            {
                lock (MemoryCache)
                {
                    MemoryCache[iconUrl] = source;
                }
            }
            return source;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<string?> EnsureLocalFileAsync(string iconUrl)
    {
        try
        {
            if (!Uri.TryCreate(iconUrl, UriKind.Absolute, out var uri) || uri is null)
            {
                return null;
            }

            if (uri.IsFile)
            {
                return File.Exists(uri.LocalPath) ? uri.LocalPath : null;
            }

            var fileName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(iconUrl)))[..24]
                + Path.GetExtension(uri.AbsolutePath);
            if (string.IsNullOrEmpty(Path.GetExtension(fileName)))
            {
                fileName += ".img";
            }

            var localPath = Path.Combine(CacheDirectory, fileName);
            if (File.Exists(localPath))
            {
                return localPath;
            }

            using var response = await Http.GetAsync(uri);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            await using var file = File.Create(localPath);
            await stream.CopyToAsync(file);
            return localPath;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
