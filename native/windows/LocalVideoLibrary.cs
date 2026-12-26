using System;
using System.Collections.Generic;
using System.IO;

namespace Viora.WinUI;

internal enum AddVideo { Added, Duplicate, Full, Invalid }

/// <summary>Bounded, session-only list of paths explicitly selected by the user.</summary>
internal sealed class LocalVideoLibrary
{
    internal static readonly IReadOnlyList<string> Extensions =
        [".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".wmv", ".ts"];
    private const int Limit = 32;
    private readonly List<string> _paths = [];
    public IReadOnlyList<string> Paths => _paths;

    public AddVideo Add(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            string.IsNullOrEmpty(Path.GetFileName(path))) return AddVideo.Invalid;
        string suffix = Path.GetExtension(path);
        bool supported = false;
        foreach (var extension in Extensions)
            if (string.Equals(extension, suffix, StringComparison.OrdinalIgnoreCase)) { supported = true; break; }
        if (!supported) return AddVideo.Invalid;
        // Windows supports case-sensitive directories; different exact paths can be distinct files.
        if (_paths.Contains(path)) return AddVideo.Duplicate;
        if (_paths.Count == Limit) return AddVideo.Full;
        _paths.Add(path);
        return AddVideo.Added;
    }
}
