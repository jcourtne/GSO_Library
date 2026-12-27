using GSO_Library.Models;
using GSO_Library.Services;
using Xunit;

namespace GSO_Library.Tests;

public class SeasonDownloadTokenServiceTests
{
    private const string Key = "unit-test-secret-key-that-is-at-least-32-bytes";

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Validate_BeforeExpiry_True_AfterExpiry_False()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero));
        var service = new SeasonDownloadTokenService(Key, time);
        var season = new Season { Id = 4, SharePasswordHash = "hash" };

        var token = service.Create(season);

        time.Now += SeasonDownloadTokenService.Lifetime - TimeSpan.FromSeconds(1);
        Assert.True(service.Validate(token, season));

        time.Now += TimeSpan.FromSeconds(2);
        Assert.False(service.Validate(token, season));
    }

    [Fact]
    public void Validate_DifferentSecretKey_False()
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var season = new Season { Id = 4 };
        var token = new SeasonDownloadTokenService(Key, time).Create(season);

        Assert.False(new SeasonDownloadTokenService(Key + "x", time).Validate(token, season));
    }

    [Fact]
    public void Validate_TamperedPayload_False()
    {
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var service = new SeasonDownloadTokenService(Key, time);
        var season = new Season { Id = 4 };
        var token = service.Create(season);

        // Re-sign nothing: swap in a payload with a far-future expiry but keep the old MAC.
        var forgedPayload = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
            System.Text.Encoding.UTF8.GetBytes($"4.{long.MaxValue}"));
        var forged = $"{forgedPayload}.{token.Split('.')[1]}";

        Assert.False(service.Validate(forged, season));
    }
}
