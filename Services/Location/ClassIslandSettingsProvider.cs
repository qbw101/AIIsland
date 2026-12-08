using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.AISmartClass.Models;

namespace ClassIsland.AISmartClass.Services.Location;

/// <summary>
/// 从 ClassIsland 本地 Settings.json 读取天气定位数据，并自动分辨城市选择/坐标定位。
/// 路径为 &lt;ClassIsland 安装目录&gt;/data/Settings.json。
/// </summary>
public sealed class ClassIslandSettingsProvider : ILocationProvider
{
    public LocationProviderType ProviderType => LocationProviderType.ClassIslandSettings;

    public string DisplayName => "ClassIsland 本地设置";

    private readonly Func<string> _getInstallDirectory;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _cityLookupGate = new(1, 1);
    private CityCoordinates? _cachedCity;

    public ClassIslandSettingsProvider(Func<string> getInstallDirectory)
        : this(getInstallDirectory, Http) { }

    internal ClassIslandSettingsProvider(Func<string> getInstallDirectory, HttpClient http)
    {
        _getInstallDirectory = getInstallDirectory;
        _http = http;
    }

    public async Task<GeoLocation?> GetLocationAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ResolveSettingsPath();
        Logger.Info($"[天气] 读取 ClassIsland 定位设置；路径={path ?? "未找到"}");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Logger.Info($"ClassIsland 本地设置文件不存在: {path}");
            return null;
        }

        try
        {
            JsonElement root;
            await using (var stream = File.OpenRead(path))
                root = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct).ConfigureAwait(false);
            if (root.ValueKind != JsonValueKind.Object)
            {
                Logger.Info("ClassIsland 设置文件格式无效，无法解析为 JSON 对象");
                return null;
            }

            var source = GetIntOrDefault(root, "WeatherLocationSource", 0);
            var cityName = GetStringOrDefault(root, "CityName", "").Trim();

            // WeatherLocationSource == 1 表示坐标定位模式
            if (source == 1)
            {
                if (!TryGetDouble(root, "WeatherLatitude", out var lat) ||
                    !TryGetDouble(root, "WeatherLongitude", out var lon) || !IsValidCoordinate(lat, lon))
                {
                    Logger.Info("ClassIsland 坐标定位模式未找到 WeatherLatitude/WeatherLongitude");
                    return null;
                }

                if (Math.Abs(lat) < double.Epsilon && Math.Abs(lon) < double.Epsilon)
                {
                    Logger.Info("ClassIsland 坐标定位模式坐标为 (0, 0)，视为未设置");
                    return null;
                }

                var coordinateLocation = new GeoLocation
                {
                    Latitude = lat,
                    Longitude = lon,
                    Address = string.IsNullOrWhiteSpace(cityName) ? $"坐标定位（{lat:F4}, {lon:F4}）" : cityName,
                    Provider = $"{DisplayName} · 坐标定位"
                };
                Logger.Info($"[天气] 已读取 ClassIsland 坐标定位：{coordinateLocation.Address}，" +
                            $"坐标=({lat:F4}, {lon:F4})");
                return coordinateLocation;
            }

            // 城市选择模式：通过 CityId 查询城市坐标
            var cityId = GetStringOrDefault(root, "CityId", "").Trim();
            if (string.IsNullOrWhiteSpace(cityId))
            {
                Logger.Info("ClassIsland 城市选择模式未找到 CityId");
                return null;
            }

            var cityLocation = await ResolveCityLocationAsync(cityId, ct).ConfigureAwait(false);
            if (cityLocation == null)
            {
                Logger.Info($"无法通过 CityId 解析城市坐标: {cityId}");
                return null;
            }

            var location = new GeoLocation
            {
                Latitude = cityLocation.Latitude,
                Longitude = cityLocation.Longitude,
                Address = string.IsNullOrWhiteSpace(cityName) ? cityLocation.Name : cityName,
                Provider = $"{DisplayName} · 城市选择",
                CityId = cityLocation.Id
            };
            Logger.Info($"[天气] 已解析 ClassIsland 城市定位：{location.Address}，" +
                        $"坐标=({location.Latitude:F4}, {location.Longitude:F4})");
            return location;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Info($"读取 ClassIsland 本地设置失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 通过小米天气 location/city/info 接口把 CityId 解析为经纬度。
    /// </summary>
    private async Task<CityCoordinates?> ResolveCityLocationAsync(string cityId, CancellationToken ct)
    {
        await _cityLookupGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedCity is { } cached && string.Equals(cached.Id, cityId, StringComparison.OrdinalIgnoreCase))
                return cached;

            var encodedKey = Uri.EscapeDataString(cityId);
            var uri = $"https://weatherapi.market.xiaomi.com/wtr-v3/location/city/info?locationKey={encodedKey}&locale=zh_cn";
            Logger.Info($"[天气] 请求小米城市坐标；CityId={cityId}");
            var json = await _http.GetStringAsync(uri, ct).ConfigureAwait(false);
            var cities = JsonSerializer.Deserialize<CityInfo[]>(json, JsonOptions);
            var city = cities?.FirstOrDefault(c =>
                c is { Status: 0 } && string.Equals(c.LocationKey, cityId, StringComparison.OrdinalIgnoreCase));

            if (city == null ||
                !TryParseDouble(city.Latitude, out var lat) ||
                !TryParseDouble(city.Longitude, out var lon) || !IsValidCoordinate(lat, lon))
            {
                Logger.Warn($"[天气] 小米城市坐标响应无效；CityId={cityId}");
                return null;
            }

            var name = string.IsNullOrWhiteSpace(city.Name)
                ? cityId
                : $"{city.Name} ({city.Affiliation})".TrimEnd(' ', '(');

            Logger.Info($"[天气] 小米城市坐标解析成功；CityId={cityId}，城市={name}，" +
                        $"坐标=({lat:F4}, {lon:F4})");
            return _cachedCity = new CityCoordinates(city.LocationKey!, lat, lon, name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Logger.Warn("[天气] 查询城市坐标超时，将在下次请求时重试");
            return null;
        }
        catch (Exception ex)
        {
            // SSL 握手失败、代理未开启、断网都属于用户网络环境问题，天气会走回退逻辑，
            // 按警告记录即可，避免把环境问题当成插件缺陷上报。
            Logger.Warn($"[天气] 解析 ClassIsland 城市坐标失败: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally { _cityLookupGate.Release(); }
    }

    /// <summary>
    /// 解析 ClassIsland Settings.json 的完整路径。
    /// 优先使用用户指定的安装目录；未指定时尝试自动探测常见位置。
    /// </summary>
    private string? ResolveSettingsPath()
    {
        var configured = _getInstallDirectory()?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.Combine(configured!, "data", "Settings.json");

        var detected = DetectInstallDirectory();
        if (!string.IsNullOrWhiteSpace(detected))
            return Path.Combine(detected, "data", "Settings.json");

        return null;
    }

    /// <summary>
    /// 自动探测 ClassIsland 安装目录。
    /// 依次检查：当前进程启动目录、常见 Program Files 路径、用户下载目录。
    /// </summary>
    public static string? DetectInstallDirectory()
    {
        try
        {
            var candidates = new[]
            {
                GetExecutableDirectory(),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClassIsland"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ClassIsland"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassIsland"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ClassIsland"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "ClassIsland"),
            };

            return candidates
                .Where(static x => !string.IsNullOrWhiteSpace(x))
                .FirstOrDefault(static x => Directory.Exists(x) && File.Exists(Path.Combine(x, "ClassIsland.exe")));
        }
        catch (Exception ex)
        {
            Logger.Info($"自动探测 ClassIsland 安装目录失败: {ex.Message}");
            return null;
        }
    }

    private static string? GetExecutableDirectory()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return null;
            var directory = Path.GetDirectoryName(path);
            if (directory == null) return null;

            // 如果当前进程是插件 DLL 宿主（如 testhost），向上回退到可能的 ClassIsland 根目录
            var current = new DirectoryInfo(directory);
            while (current != null)
            {
                if (File.Exists(Path.Combine(current.FullName, "ClassIsland.exe")))
                    return current.FullName;
                current = current.Parent;
            }

            return directory;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetDouble(JsonElement root, string propertyName, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(propertyName, out var element))
            return false;

        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetDouble(out value);

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryParseDouble(string? value, out double result)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    private static bool IsValidCoordinate(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;

    private static string GetStringOrDefault(JsonElement root, string propertyName, string defaultValue)
    {
        if (!root.TryGetProperty(propertyName, out var element))
            return defaultValue;

        if (element.ValueKind == JsonValueKind.String)
            return element.GetString() ?? defaultValue;

        return defaultValue;
    }

    private static int GetIntOrDefault(JsonElement root, string propertyName, int defaultValue)
    {
        if (!root.TryGetProperty(propertyName, out var element))
            return defaultValue;

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value))
            return value;

        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out var parsed))
            return parsed;

        return defaultValue;
    }

    private sealed record CityCoordinates(string Id, double Latitude, double Longitude, string Name);

    private sealed class CityInfo
    {
        [JsonPropertyName("locationKey")]
        public string? LocationKey { get; set; }
        [JsonPropertyName("status")]
        public int Status { get; set; }
        [JsonPropertyName("latitude")]
        public string? Latitude { get; set; }
        [JsonPropertyName("longitude")]
        public string? Longitude { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("affiliation")]
        public string? Affiliation { get; set; }
    }
}
