namespace Syzygy.Core;

// Server device API DTOs (JSON, camelCase). See docs/ARCHITECTURE.md "Device API".

public sealed record PairRequest(string Code, string DeviceName);
public sealed record PairResponse(string DeviceToken);
public sealed record AccountInfo(string Id, ProviderKind Kind, string DisplayName, string Email);
public sealed record TokenResponse(string AccessToken, DateTimeOffset ExpiresUtc);
public sealed record ErrorResponse(string Error);
