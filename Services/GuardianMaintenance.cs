namespace ProtectedApp.Services;

/// <summary>
/// The elevated installer is the only writer of the maintenance flag. The
/// unelevated panel may read it, and refuses --shutdown-for-update unless the
/// flag is present and recent.
/// </summary>
public static class GuardianMaintenance
{
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(10);

    public static bool IsActive()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ProtectedApp", "guardian-maintenance.flag");
            if (!File.Exists(path)) return false;
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
            return age >= TimeSpan.FromMinutes(-2) && age <= MaximumAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
