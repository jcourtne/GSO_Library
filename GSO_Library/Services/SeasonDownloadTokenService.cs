using System.Security.Cryptography;
using System.Text;
using GSO_Library.Models;
using Microsoft.AspNetCore.WebUtilities;

namespace GSO_Library.Services;

/// <summary>
/// Issues and validates short-lived tokens that let a browser download a season share zip via a
/// plain link (no custom headers), after the share password has been checked by prepare-download.
/// Tokens are stateless HMACs so they work across instances and restarts.
/// </summary>
public interface ISeasonDownloadTokenService
{
    string Create(Season season);
    bool Validate(string? token, Season season);
}

public class SeasonDownloadTokenService : ISeasonDownloadTokenService
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const string Purpose = "season-download-v1";

    private readonly byte[] _key;
    private readonly TimeProvider _time;

    public SeasonDownloadTokenService(string secretKey, TimeProvider time)
    {
        // Derive a purpose-specific key so these tokens can never be confused with JWTs.
        _key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secretKey), Encoding.UTF8.GetBytes(Purpose));
        _time = time;
    }

    public string Create(Season season)
    {
        var expiry = _time.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds();
        var payload = $"{season.Id}.{expiry}";
        return $"{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payload))}.{WebEncoders.Base64UrlEncode(ComputeMac(season, expiry))}";
    }

    public bool Validate(string? token, Season season)
    {
        if (string.IsNullOrEmpty(token)) return false;
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 2) return false;

            var payload = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(parts[0])).Split('.');
            if (payload.Length != 2
                || !int.TryParse(payload[0], out var seasonId)
                || !long.TryParse(payload[1], out var expiry))
                return false;

            if (seasonId != season.Id) return false;
            if (_time.GetUtcNow().ToUnixTimeSeconds() > expiry) return false;

            var mac = WebEncoders.Base64UrlDecode(parts[1]);
            return CryptographicOperations.FixedTimeEquals(mac, ComputeMac(season, expiry));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // The password hash is part of the MAC, so changing or removing the password revokes outstanding tokens.
    private byte[] ComputeMac(Season season, long expiry) =>
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{season.Id}|{expiry}|{season.SharePasswordHash ?? ""}"));
}
