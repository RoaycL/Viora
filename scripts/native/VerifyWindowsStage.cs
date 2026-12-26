#:property PublishAot=false
// Inspect an unpackaged native publish folder without starting the application.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string stem = "Viora.Native.Windows";
const string app = stem + ".exe";
const string managed = stem + ".dll";
const string core = "viora_core.dll";
const string usage = "Usage: VerifyWindowsStage <publish-folder> <a.b.c.d> [--verify-signatures <cert-sha256> <tree-sha256>]";

try
{
    bool verify = args.Length == 5 && args[2] == "--verify-signatures";
    if ((!verify && args.Length != 2) || (verify && (!IsSha256(args[3]) || !IsSha256(args[4]))) ||
        !Regex.IsMatch(args[1], @"\A(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){3}\z") ||
        !Version.TryParse(args[1], out var version) || args[1].Split('.').Any(x => !ushort.TryParse(x, out _)))
        throw new ArgumentException(usage);
    if (verify && !OperatingSystem.IsWindows())
        throw new InvalidDataException("Authenticode verification requires Windows. Run without --verify-signatures for inspection only.");

    string stage = Path.GetFullPath(args[0]);
    var scratch = Directory.CreateTempSubdirectory("viora-stage-");
    object result;
    try
    {
        // All checks and hashes use this private snapshot, not mutable source paths.
        string relative = Path.GetRelativePath(stage, scratch.FullName);
        if (relative.Split(Path.DirectorySeparatorChar)[0] != ".." && !Path.IsPathRooted(relative))
            throw new InvalidDataException("Publish folder contains the temporary snapshot directory; use an independent stage.");
        var files = Snapshot(stage, scratch.FullName);
        foreach (string file in new[] { app, managed, core, "coreclr.dll", "hostfxr.dll", "hostpolicy.dll",
                                       stem + ".deps.json", stem + ".runtimeconfig.json" })
            if (!files.ContainsKey(file) || new FileInfo(Path.Join(scratch.FullName, file)).Length == 0)
                throw new InvalidDataException($"Missing nonempty {file} at the root of the publish folder.");

        string appPath = Path.Join(scratch.FullName, app);
        string managedPath = Path.Join(scratch.FullName, managed);
        string corePath = Path.Join(scratch.FullName, core);
        using var host = InspectPe(appPath, dll: false);
        using var rust = InspectPe(corePath, dll: true);
        // WinExe produces a managed DLL filename without the PE DLL bit.
        using var assembly = InspectPe(managedPath, dll: false);
        if (host.HasMetadata || host.PEHeaders.PEHeader!.Subsystem != Subsystem.WindowsGui || rust.HasMetadata)
            throw new InvalidDataException("Expected a native GUI EXE and native Rust DLL.");
        if (!assembly.HasMetadata)
            throw new InvalidDataException("Missing managed application metadata.");

        var metadata = assembly.GetMetadataReader();
        var definition = metadata.GetAssemblyDefinition();
        if (metadata.GetString(definition.Name) != stem || definition.Version != version)
            throw new InvalidDataException($"Expected managed identity {stem} version {version}.");
        string configuration = Configuration(metadata, definition);
        if (configuration is not ("Debug" or "Release") || (verify && configuration != "Release"))
            throw new InvalidDataException("Expected Release configuration for Authenticode verification.");

        string? hostVersion = null;
        if (OperatingSystem.IsWindows())
        {
            var info = FileVersionInfo.GetVersionInfo(appPath);
            hostVersion = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            // .NET's Windows apphost copies the managed assembly's Win32 resources.
            if (hostVersion != version.ToString() || info.OriginalFilename is not (app or managed))
                throw new InvalidDataException($"EXE resources do not match the preview name and version {version}.");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, data) in files)
            hash.AppendData(Encoding.UTF8.GetBytes($"{data}\0{name}\n"));
        string tree = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (verify)
        {
            if (!tree.Equals(args[4], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Staged folder SHA-256 differs from the trusted tree digest.");
            foreach (string path in new[] { appPath, managedPath, corePath })
                VerifySignature(path, args[3]);
        }
        result = new
        {
            entry_point = app, version = definition.Version.ToString(), configuration, architecture = "win-x64",
            exe_file_version = hostVersion, tree_sha256 = tree,
            signature_verification = verify ? "app-binaries-authenticode-verified" : "not-verified",
            signer_certificate_sha256 = verify ? args[3].ToLowerInvariant() : null,
            files
        };
    }
    finally
    {
        scratch.Delete(recursive: true);
    }
    Console.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException
                           or UnauthorizedAccessException or BadImageFormatException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"Windows preview preflight: {ex.Message}");
    return 1;
}

static bool IsSha256(string value) => Regex.IsMatch(value, @"\A[0-9a-fA-F]{64}\z");

static SortedDictionary<string, string> Snapshot(string stage, string scratch)
{
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
    CopyTree(new DirectoryInfo(stage), "");
    return files;

    void CopyTree(DirectoryInfo dir, string prefix)
    {
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 || !dir.Exists)
            throw new InvalidDataException("Expected an independent publish folder, not a link.");
        foreach (var item in dir.EnumerateFileSystemInfos())
        {
            string name = item.Name;
            string key = prefix + name;
            string folded = name.ToLowerInvariant();
            if (name.Any(c => c < ' ' || "\\:*?\"<>|".Contains(c)) || name.EndsWith(' ') || name.EndsWith('.') ||
                !names.Add(key) || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Ambiguous, unsupported or linked stage entry: {key}");
            if (folded is "viora.exe" or "flutter_windows.dll" or "libflutter.so" or "flutter_assets" or
                "kernel_blob.bin" or "isolate_snapshot_data" or "vm_snapshot_data")
                throw new InvalidDataException($"Stable Flutter entry found: {key}");
            string dest = Path.Join(scratch, key);
            if (item is DirectoryInfo child)
            {
                Directory.CreateDirectory(dest);
                CopyTree(child, key + "/");
            }
            else
            {
                File.Copy(item.FullName, dest);
                using var stream = File.OpenRead(dest);
                files.Add(key, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
            }
        }
    }
}

static PEReader InspectPe(string path, bool dll)
{
    var reader = new PEReader(File.OpenRead(path));
    try
    {
        var headers = reader.PEHeaders;
        var flags = headers.CoffHeader.Characteristics;
        if (headers.PEHeader?.Magic != PEMagic.PE32Plus || headers.CoffHeader.Machine != Machine.Amd64 ||
            !flags.HasFlag(Characteristics.ExecutableImage) || flags.HasFlag(Characteristics.Dll) != dll)
            throw new InvalidDataException($"{Path.GetFileName(path)} is not the expected Windows x64 PE.");
        return reader;
    }
    catch
    {
        reader.Dispose();
        throw;
    }
}

static string Configuration(MetadataReader reader, AssemblyDefinition assembly)
{
    string? configuration = null;
    foreach (var handle in assembly.GetCustomAttributes())
    {
        var attribute = reader.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
            continue;
        var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference)
            continue;
        var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (reader.GetString(type.Namespace) != "System.Reflection" ||
            reader.GetString(type.Name) != "AssemblyConfigurationAttribute")
            continue;
        var value = reader.GetBlobReader(attribute.Value);
        if (configuration is not null || value.ReadUInt16() != 1)
            throw new InvalidDataException("Ambiguous assembly configuration.");
        configuration = value.ReadSerializedString();
    }
    return configuration ?? throw new InvalidDataException("Missing assembly configuration.");
}

static void VerifySignature(string path, string pin)
{
    // Windows exposes both catalog and embedded signatures. Require an embedded signature.
    // The pin is SHA-256 of the DER certificate, not the default SHA-1 thumbprint.
    var process = new ProcessStartInfo
    {
        FileName = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe"),
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };
    process.Environment["VIORA_PREFLIGHT_FILE"] = path;
    foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", """
        $ErrorActionPreference = 'Stop'
        $signature = Get-AuthenticodeSignature -LiteralPath $env:VIORA_PREFLIGHT_FILE
        if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or !$signature.SignerCertificate) {
            [Console]::Error.WriteLine("Expected a valid embedded Authenticode signature; Windows reported: " + $signature.Status)
            exit 1
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            [Console]::WriteLine([BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', ''))
        } finally { $sha.Dispose() }
        """ })
        process.ArgumentList.Add(argument);
    using var child = Process.Start(process) ?? throw new InvalidDataException("Could not start Windows Authenticode verification.");
    var output = child.StandardOutput.ReadToEndAsync();
    var error = child.StandardError.ReadToEndAsync();
    if (!child.WaitForExit(30_000))
    {
        child.Kill(entireProcessTree: true);
        throw new InvalidDataException("Windows Authenticode verification timed out.");
    }
    if (child.ExitCode != 0)
        throw new InvalidDataException($"{Path.GetFileName(path)}: {error.GetAwaiter().GetResult().Trim()}");
    if (!output.GetAwaiter().GetResult().Trim().Equals(pin, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"{Path.GetFileName(path)} certificate does not match the pinned SHA-256.");
}
