namespace Jellyfin.Plugin.Torr2Jelly.Api.Dtos;

/// <summary>One request as a user (their own) or an administrator (any) sees it.</summary>
public sealed class RequestViewDto
{
    public Guid Id { get; set; }

    /// <summary>movie | series.</summary>
    public string Kind { get; set; } = "movie";

    public int TmdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }

    /// <summary>Who asked; for a regular user only their own requests are listed, so this is their own name.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>The caller sent (or joined) this request.</summary>
    public bool Mine { get; set; }

    /// <summary>How many users asked for it.</summary>
    public int Requesters { get; set; } = 1;

    public DateTime CreatedUtc { get; set; }
    public DateTime? DecidedUtc { get; set; }

    /// <summary>The administrator who approved or rejected it (administrators only).</summary>
    public string? DecidedBy { get; set; }

    /// <summary>pending | approved | rejected (what was decided).</summary>
    public string Status { get; set; } = "pending";

    /// <summary>
    /// Where the title is now: pending (waits for approval), rejected, searching (approved, a release is being looked
    /// for), ready (in the library with a stream), not_found (no release yet; checked again later), error.
    /// </summary>
    public string State { get; set; } = "pending";

    /// <summary>Stable code of why the title is not there (a discovery reason, a placeholder error, ...).</summary>
    public string? Reason { get; set; }

    /// <summary>The automatic check's own explanation (text), when it has one.</summary>
    public string? Message { get; set; }

    /// <summary>The administrator's note when rejecting.</summary>
    public string? Note { get; set; }

    public DateTime? LastCheckedUtc { get; set; }
    public DateTime? NextCheckUtc { get; set; }

    /// <summary>When the title was first seen in the library with a stream.</summary>
    public DateTime? ReadyUtc { get; set; }

    /// <summary>Ready, but in a library the caller may not open (their own request, approved by an administrator).</summary>
    public bool ReadyElsewhere { get; set; }

    /// <summary>
    /// Administrators only: the title is already in the library, in a library the requester may not open; the
    /// requester was not told.
    /// </summary>
    public bool InHiddenLibrary { get; set; }

    /// <summary>The Jellyfin item, once it exists (placeholder or real).</summary>
    public Guid? ItemId { get; set; }
}

/// <summary>What the requests UI needs to know about the caller.</summary>
public sealed class RequestConfigDto
{
    public bool Enabled { get; set; }
    public bool AutoApprove { get; set; }
    public bool IsAdmin { get; set; }

    /// <summary>Requests allowed per window; 0 = no limit (always 0 for an administrator).</summary>
    public int Limit { get; set; }

    public int Days { get; set; }

    /// <summary>Requests the caller sent within the window.</summary>
    public int Used { get; set; }

    /// <summary>The caller's open requests that are not in the library yet (for a badge).</summary>
    public int Open { get; set; }

    /// <summary>Requests waiting for an administrator (administrators only, else 0).</summary>
    public int PendingForAdmin { get; set; }
}

public sealed class CreateRequestDto
{
    /// <summary>movie | series (tv and show are accepted too).</summary>
    public string? Kind { get; set; }

    public int TmdbId { get; set; }

    /// <summary>Optional TMDb poster URL of the search result; anything that is not an image.tmdb.org URL is dropped.</summary>
    public string? PosterUrl { get; set; }
}

public sealed class RejectRequestDto
{
    public string? Note { get; set; }
}

/// <summary>A TMDb match for the requests search: the title, whether it is in the library and whether it was requested.</summary>
public sealed class RequestSearchResultDto
{
    public int TmdbId { get; set; }
    public string Kind { get; set; } = "movie";
    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterUrl { get; set; }

    /// <summary>"stream", "placeholder" or null.</summary>
    public string? InLibraryAs { get; set; }

    public Guid? ItemId { get; set; }

    /// <summary>The open request for this title, if any (state as in <see cref="RequestViewDto.State"/>).</summary>
    public Guid? RequestId { get; set; }

    public string? RequestState { get; set; }

    /// <summary>The caller already asked for it.</summary>
    public bool RequestedByMe { get; set; }
}
