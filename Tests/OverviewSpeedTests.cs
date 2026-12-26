using System.Text.Json;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Api.Dtos;
using Jellyfin.Plugin.Torr2Jelly.Engine;

/// <summary>Download and upload speed of all torrents on the overview: parsing, summing and the DTO.</summary>
public static class OverviewSpeedTests
{
    private static TorrTorrent T(double? down, double? up) => new() { Hash = new string('a', 40), Title = "Sample Movie", DownloadSpeed = down, UploadSpeed = up };

    public static void Run(Action<bool, string> check)
    {
        var json = "[" +
            "{\"hash\":\"" + new string('a', 40) + "\",\"title\":\"Sample Movie\",\"download_speed\":1234.5,\"upload_speed\":67.25}," +
            "{\"hash\":\"" + new string('b', 40) + "\",\"title\":\"Sample Show\"}," +
            "{\"hash\":\"" + new string('c', 40) + "\",\"title\":\"Sample Clip\",\"download_speed\":0,\"upload_speed\":0}]";
        var list = JsonSerializer.Deserialize<List<TorrTorrent>>(json)!;
        check(list.Count == 3, "speeds: the list is read");
        check(list[0].DownloadSpeed == 1234.5 && list[0].UploadSpeed == 67.25, "speeds: fractional values are read");
        check(list[1].DownloadSpeed == null && list[1].UploadSpeed == null, "speeds: absent fields stay null");
        check(list[2].DownloadSpeed == 0 && list[2].UploadSpeed == 0, "speeds: zero stays zero, not null");

        check(StatusController.TotalSpeeds(null) == null, "total speeds: no list means unknown");
        var empty = StatusController.TotalSpeeds(new List<TorrTorrent>());
        check(empty is { Down: 0, Up: 0 }, "total speeds: an empty list is zero");
        var sum = StatusController.TotalSpeeds(new[] { T(100.5, 10), T(200, 5.5), T(0, 0) });
        check(sum is { Down: 300.5, Up: 15.5 }, "total speeds: speeds are summed");
        check(StatusController.TotalSpeeds(list) is { Down: 1234.5, Up: 67.25 }, "total speeds: parsed list is summed, missing counts as zero");

        var noisy = StatusController.TotalSpeeds(new TorrTorrent?[]
        {
            null, T(null, null), T(-50, -5), T(double.NaN, double.NaN),
            T(double.PositiveInfinity, double.NegativeInfinity), T(double.NegativeInfinity, double.PositiveInfinity),
            T(10, 2), T(null, 3)
        }!);
        check(noisy is { Down: 10, Up: 5 }, "total speeds: null, negative, NaN and infinite values are ignored");

        var dto = new TorrServerHealthDto { Online = true, ActiveTorrents = 2, DownloadBytesPerSecond = 300.5, UploadBytesPerSecond = 15.5 };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(dto));
        var root = doc.RootElement;
        check(root.GetProperty("DownloadBytesPerSecond").GetDouble() == 300.5 && root.GetProperty("UploadBytesPerSecond").GetDouble() == 15.5, "overview dto: speeds are serialized");
        using var unknown = JsonDocument.Parse(JsonSerializer.Serialize(new TorrServerHealthDto()));
        check(unknown.RootElement.GetProperty("DownloadBytesPerSecond").ValueKind == JsonValueKind.Null, "overview dto: unknown speed is null");
    }
}
