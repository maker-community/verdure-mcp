namespace Verdure.Mcp.Domain.Entities;

/// <summary>
/// Represents an API token for authentication
/// </summary>
public class ApiToken
{
    /// <summary>
    /// Unique identifier for the token
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// User ID from Keycloak (sub claim)
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// The token value (hashed for security)
    /// </summary>
    public required string TokenHash { get; set; }

    /// <summary>
    /// Deterministic SHA-256 (hex) of the raw token, used for O(1) lookup.
    /// Tokens created before this column existed are null and fall back to a full scan.
    /// </summary>
    public string? TokenLookupHash { get; set; }

    /// <summary>
    /// Name/description for the token
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// Whether the token is currently active
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// When the token was created
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When the token expires (null means never expires)
    /// </summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>
    /// When the token was last used
    /// </summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// Daily image generation limit
    /// </summary>
    public int DailyImageLimit { get; set; } = 10;

    /// <summary>
    /// Number of images generated today
    /// </summary>
    public int TodayImageCount { get; set; }

    /// <summary>
    /// Date when the daily count was last reset
    /// </summary>
    public DateTime? LastImageCountReset { get; set; }
}
