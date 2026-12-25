using System;
using System.IO;

namespace Viora.WinUI.EngineTrial;

/// <summary>Where the engine keeps its things on this computer.</summary>
internal static class EnginePlaces
{
    /// <summary>The database, pictures and subtitles. The folder's name is from the first trial; what is in it stays.</summary>
    internal static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Viora", "engine-trial");
    internal static string DownloadDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Viora");

    internal static EngineTrialSession NewSession()
    {
        Directory.CreateDirectory(DataDir);
        return new EngineTrialSession(
            Path.Combine(DataDir, "engine.sqlite"),
            typeof(EnginePlaces).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            Environment.MachineName,
            new CredentialVault());
    }
}
