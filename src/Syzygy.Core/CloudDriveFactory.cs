namespace Syzygy.Core;

public static class CloudDriveFactory
{
    public static ICloudDrive Create(ProviderKind kind, IAccessTokenSource tokens, HttpClient http) => kind switch
    {
        ProviderKind.OneDrive => new OneDriveDrive(tokens, http),
        ProviderKind.GoogleDrive => new GoogleDrive(tokens, http),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
