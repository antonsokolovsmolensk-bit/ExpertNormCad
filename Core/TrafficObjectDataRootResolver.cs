using System;
using System.IO;

namespace ExpertNormCAD.Core;

/// <summary>
/// Local per-user storage contract for Traffic and other object-scoped derived data.
/// This deliberately does not use FieldMediaRootFolder, ServerFolderPath, LocalEncprojPath,
/// network shares, or the HCE600 working directories.
/// </summary>
public static class TrafficObjectDataRootResolver
{
    public static string GetLocalDataRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            throw new InvalidOperationException("Windows LocalApplicationData is unavailable; Traffic storage cannot be resolved safely.");

        return Path.GetFullPath(Path.Combine(local, "ExpertNormCAD"));
    }

    public static string GetObjectWorkspaceRoot(string objectId)
    {
        ValidateObjectId(objectId);
        return Path.Combine(GetLocalDataRoot(), "Objects", objectId);
    }

    public static string GetTrafficDatabasePath(string objectId) =>
        TrafficAnalysisStore.GetDatabasePath(GetLocalDataRoot(), objectId);

    public static string InitializeTrafficDatabase(string objectId) =>
        TrafficAnalysisStore.Initialize(GetLocalDataRoot(), objectId);

    private static void ValidateObjectId(string objectId)
    {
        if (string.IsNullOrWhiteSpace(objectId) || objectId.Length > 64)
            throw new ArgumentException("A non-empty ObjectId of at most 64 characters is required.", nameof(objectId));

        foreach (char c in objectId)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
                throw new ArgumentException("ObjectId may contain only ASCII letters, digits, '-' and '_'.", nameof(objectId));
        }
    }
}
