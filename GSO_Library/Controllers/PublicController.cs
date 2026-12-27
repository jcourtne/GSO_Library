using GSO_Library.Dtos;
using GSO_Library.Models;
using GSO_Library.Repositories;
using GSO_Library.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace GSO_Library.Controllers;

[ApiController]
[Route("api/public")]
[AllowAnonymous]
public class PublicController(
    SeasonRepository seasonRepo,
    ISeasonZipCacheService zipCache,
    InstrumentSortOrderRepository sortOrderRepo,
    ISeasonDownloadTokenService downloadTokens,
    IWebHostEnvironment env) : ControllerBase
{
    private const string DownloadCookie = "season_dl";

    private static bool ValidatePassword(Season season, string? provided)
    {
        if (season.SharePasswordHash == null) return true;
        if (provided == null) return false;
        return new PasswordHasher<object>()
            .VerifyHashedPassword(null!, season.SharePasswordHash, provided) != PasswordVerificationResult.Failed;
    }

    [HttpGet("seasons/{token}")]
    public async Task<ActionResult<SeasonPublicDto>> GetPublicSeason(string token)
    {
        var season = await seasonRepo.GetSeasonByShareTokenAsync(token);
        if (season == null) return NotFound();

        var pw = Request.Headers["X-Share-Password"].FirstOrDefault();
        if (!ValidatePassword(season, pw))
            return Ok(new SeasonPublicDto { Name = season.Name, RequiresPassword = true });

        await seasonRepo.RecordPageAccessAsync(season.Id);

        var sortPositions = await GetDefaultSortPositionsAsync();
        return Ok(BuildDto(season, sortPositions));
    }

    [HttpPost("seasons/{token}/prepare-download")]
    public async Task<IActionResult> PrepareDownload(string token,
        [FromQuery] string? scorePartType = null, [FromQuery] int? instrumentId = null,
        [FromQuery] int? familyId = null, [FromQuery] int? arrangementId = null)
    {
        if (scorePartType != null && !ScorePartType.All.Contains(scorePartType))
            return BadRequest("Invalid scorePartType");

        var season = await seasonRepo.GetSeasonByShareTokenAsync(token);
        if (season == null) return NotFound();

        var pw = Request.Headers["X-Share-Password"].FirstOrDefault();
        if (!ValidatePassword(season, pw)) return Unauthorized();

        if (arrangementId.HasValue && !season.Arrangements.Any(a => a.Id == arrangementId.Value && a.QualifiesForEnsemble(season.EnsembleId)))
            return BadRequest("Invalid arrangementId");

        var zipKey = zipCache.BuildZipKey(scorePartType, instrumentId, familyId, arrangementId);
        await zipCache.EnsureGeneratedAsync(season, zipKey, scorePartType, instrumentId, familyId, arrangementId);

        // The browser fetches the zip via a plain link, which can't send the X-Share-Password
        // header, so this short-lived HttpOnly cookie stands in for the password on that request.
        // It's scoped to this season's endpoints and never appears in a URL or request log.
        Response.Cookies.Append(DownloadCookie, downloadTokens.Create(season), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            // Cloud Run terminates TLS before the app, so Request.IsHttps is false in production.
            Secure = env.IsProduction() || Request.IsHttps,
            Path = $"/api/public/seasons/{token}",
            MaxAge = SeasonDownloadTokenService.Lifetime,
        });
        return NoContent();
    }

    [HttpGet("seasons/{token}/download")]
    [HttpHead("seasons/{token}/download")]
    public async Task<IActionResult> Download(string token,
        [FromQuery] string? scorePartType = null, [FromQuery] int? instrumentId = null,
        [FromQuery] int? familyId = null, [FromQuery] int? arrangementId = null)
    {
        if (scorePartType != null && !ScorePartType.All.Contains(scorePartType))
            return BadRequest("Invalid scorePartType");

        var season = await seasonRepo.GetSeasonByShareTokenAsync(token);
        if (season == null) return NotFound();

        var pw = Request.Headers["X-Share-Password"].FirstOrDefault();
        if (!ValidatePassword(season, pw) && !downloadTokens.Validate(Request.Cookies[DownloadCookie], season))
            return Unauthorized();

        if (arrangementId.HasValue && !season.Arrangements.Any(a => a.Id == arrangementId.Value && a.QualifiesForEnsemble(season.EnsembleId)))
            return BadRequest("Invalid arrangementId");

        var zipKey = zipCache.BuildZipKey(scorePartType, instrumentId, familyId, arrangementId);

        // HEAD lets the page confirm auth and zip availability before handing off to the
        // browser's download manager, so failures can be shown in the page.
        if (HttpMethods.IsHead(Request.Method))
        {
            await zipCache.EnsureGeneratedAsync(season, zipKey, scorePartType, instrumentId, familyId, arrangementId);
            return Ok();
        }

        await seasonRepo.RecordFileDownloadAsync(season.Id);

        var (stream, zipFileName) = await zipCache.GetOrGenerateAsync(season, zipKey, scorePartType, instrumentId, familyId, arrangementId);
        return File(stream, "application/zip", zipFileName);
    }

    private async Task<Dictionary<int, int>> GetDefaultSortPositionsAsync()
    {
        var defaultOrder = await sortOrderRepo.GetDefaultAsync();
        if (defaultOrder == null) return new Dictionary<int, int>();
        return defaultOrder.Instruments
            .Select((inst, i) => (inst.Id, Pos: i))
            .ToDictionary(x => x.Id, x => x.Pos);
    }

    private static SeasonPublicDto BuildDto(Season season, Dictionary<int, int> sortPositions)
    {
        // Only serve arrangements the season's ensemble may currently access — an arrangement
        // unlinked from this ensemble after being added stays in season_arrangements as a
        // historical record, but it (and its files) are no longer shared publicly.
        var qualifyingArrangements = season.Arrangements
            .Where(a => a.QualifiesForEnsemble(season.EnsembleId))
            .ToList();

        var validInstrumentIds = new HashSet<int>(
            qualifyingArrangements.SelectMany(a => a.Instruments.Select(i => i.Id)));

        var filteredFiles = qualifyingArrangements
            .SelectMany(a => a.Files.Select(f => (Arr: a, File: f)))
            .Where(x => MatchesTypeConfig(x.File, season))
            .ToList();

        var sections = new List<DownloadSectionDto>();

        static Dictionary<int, int> CountByArrangement<T>(IEnumerable<T> items, Func<T, int> arrangementId)
            => items.GroupBy(arrangementId).ToDictionary(g => g.Key, g => g.Count());

        static Dictionary<int, DateTime> MaxUploadedByArrangement<T>(
            IEnumerable<T> items, Func<T, int> arrangementId, Func<T, DateTime> uploadedAt)
            => items.GroupBy(arrangementId).ToDictionary(g => g.Key, g => g.Max(uploadedAt));

        // Conductor
        var conductorFiles = filteredFiles.Where(x => x.File.ScorePartType == ScorePartType.ConductorScore).ToList();
        if (conductorFiles.Count > 0)
            sections.Add(new DownloadSectionDto
            {
                Label = "Conductor's Score",
                ScorePartType = ScorePartType.ConductorScore,
                FileCount = conductorFiles.Count,
                LastUpdated = conductorFiles.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(conductorFiles, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(conductorFiles, x => x.Arr.Id, x => x.File.UploadedAt),
            });

        // Per-instrument, sorted by default score order then alphabetically
        var instrumentMap = new Dictionary<int, string>();
        var instrumentFamilyMap = new Dictionary<int, (int? FamilyId, string? FamilyName)>();
        foreach (var arr in qualifyingArrangements)
            foreach (var inst in arr.Instruments)
            {
                instrumentMap.TryAdd(inst.Id, inst.Name);
                instrumentFamilyMap.TryAdd(inst.Id, (inst.FamilyId, inst.FamilyName));
            }

        var instrumentGroups = filteredFiles
            .Where(x => x.File.InstrumentIds.Count > 0)
            .SelectMany(x => x.File.InstrumentIds
                .Where(id => validInstrumentIds.Contains(id))
                .Select(id => (x.Arr, x.File, InstrumentId: id)))
            .GroupBy(x => x.InstrumentId)
            .OrderBy(g => sortPositions.TryGetValue(g.Key, out var pos) ? pos : int.MaxValue)
            .ThenBy(g => instrumentMap.GetValueOrDefault(g.Key, ""));

        foreach (var group in instrumentGroups)
        {
            var (familyId, familyName) = instrumentFamilyMap.GetValueOrDefault(group.Key, (null, null));
            sections.Add(new DownloadSectionDto
            {
                Label = instrumentMap.GetValueOrDefault(group.Key, $"Instrument {group.Key}"),
                ScorePartType = ScorePartType.InstrumentPart,
                InstrumentId = group.Key,
                FamilyId = familyId,
                FamilyName = familyName,
                FileCount = group.Count(),
                LastUpdated = group.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(group, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(group, x => x.Arr.Id, x => x.File.UploadedAt),
            });
        }

        // Insert generic sections within their family group (after last instrument of that family),
        // falling back to before unlisted when no instruments of that family exist.
        void InsertGenericSection(DownloadSectionDto generic)
        {
            var lastIdx = -1;
            for (var i = sections.Count - 1; i >= 0; i--)
            {
                if (sections[i].FamilyName == generic.FamilyName) { lastIdx = i; break; }
            }
            if (lastIdx >= 0) sections.Insert(lastIdx + 1, generic);
            else sections.Add(generic);
        }

        var percussionFiles = filteredFiles.Where(x => x.File.ScorePartType == ScorePartType.PercussionPart).ToList();
        if (percussionFiles.Count > 0)
        {
            var percFamilyId = instrumentFamilyMap.Values
                .Where(v => v.FamilyName == "Percussion").Select(v => v.FamilyId).FirstOrDefault();
            InsertGenericSection(new DownloadSectionDto
            {
                Label = "Percussion (Generic)",
                ScorePartType = ScorePartType.PercussionPart,
                FamilyName = "Percussion",
                FamilyId = percFamilyId,
                FileCount = percussionFiles.Count,
                LastUpdated = percussionFiles.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(percussionFiles, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(percussionFiles, x => x.Arr.Id, x => x.File.UploadedAt),
            });
        }

        var voiceFiles = filteredFiles.Where(x => x.File.ScorePartType == ScorePartType.VoicePart).ToList();
        if (voiceFiles.Count > 0)
        {
            var voiceFamilyId = instrumentFamilyMap.Values
                .Where(v => v.FamilyName == "Voice").Select(v => v.FamilyId).FirstOrDefault();
            InsertGenericSection(new DownloadSectionDto
            {
                Label = "Voice (Generic)",
                ScorePartType = ScorePartType.VoicePart,
                FamilyName = "Voice",
                FamilyId = voiceFamilyId,
                FileCount = voiceFiles.Count,
                LastUpdated = voiceFiles.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(voiceFiles, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(voiceFiles, x => x.Arr.Id, x => x.File.UploadedAt),
            });
        }

        // Notation Files
        var notationSectionFiles = filteredFiles
            .Where(x => NotationExtensions.Contains(Path.GetExtension(x.File.FileName)?.ToLowerInvariant() ?? ""))
            .ToList();
        if (notationSectionFiles.Count > 0)
            sections.Add(new DownloadSectionDto
            {
                Label = "Notation Files",
                ScorePartType = ScorePartType.NotationFiles,
                FileCount = notationSectionFiles.Count,
                LastUpdated = notationSectionFiles.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(notationSectionFiles, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(notationSectionFiles, x => x.Arr.Id, x => x.File.UploadedAt),
            });

        // Playback Files
        var playbackSectionFiles = filteredFiles
            .Where(x => PlaybackExtensions.Contains(Path.GetExtension(x.File.FileName)?.ToLowerInvariant() ?? ""))
            .ToList();
        if (playbackSectionFiles.Count > 0)
            sections.Add(new DownloadSectionDto
            {
                Label = "Playback Files",
                ScorePartType = ScorePartType.PlaybackFiles,
                FileCount = playbackSectionFiles.Count,
                LastUpdated = playbackSectionFiles.Max(x => (DateTime?)x.File.UploadedAt),
                ArrangementFileCounts = CountByArrangement(playbackSectionFiles, x => x.Arr.Id),
                ArrangementLastUpdated = MaxUploadedByArrangement(playbackSectionFiles, x => x.Arr.Id, x => x.File.UploadedAt),
            });

        return new SeasonPublicDto
        {
            Name = season.Name,
            EnsembleName = season.Ensemble?.Name,
            StartDate = season.StartDate?.ToString("yyyy-MM-dd"),
            EndDate = season.EndDate?.ToString("yyyy-MM-dd"),
            RequiresPassword = false,
            Arrangements = qualifyingArrangements.Select(a => new ArrangementSummaryDto
            {
                Id = a.Id,
                Name = a.Name,
                Composers = a.Composers.ToList(),
                Arrangers = a.Arrangers.ToList(),
                Games = a.Games.Select(g => g.Name).ToList(),
            }).ToList(),
            DownloadSections = sections,
        };
    }

    private static readonly HashSet<string> PdfExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".pdf" };
    private static readonly HashSet<string> NotationExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".xml", ".mxl", ".mscz", ".dorico", ".sib" };
    private static readonly HashSet<string> PlaybackExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mid", ".midi", ".mp3", ".wav", ".flac", ".ogg" };

    private static bool MatchesTypeConfig(ArrangementFile file, Season season)
    {
        var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? "";
        if (PdfExtensions.Contains(ext)) return season.ShareIncludePdf;
        if (NotationExtensions.Contains(ext)) return season.ShareIncludeNotation;
        if (PlaybackExtensions.Contains(ext)) return season.ShareIncludePlayback;
        return false;
    }
}
