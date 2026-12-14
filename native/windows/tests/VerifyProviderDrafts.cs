#!/usr/bin/env dotnet
#:include ../ProviderDraftStore.cs
#:property PublishAot=false
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Viora.WinUI;

if (args.Length != 1) throw new ArgumentException("Usage: VerifyProviderDrafts <native Viora Rust library>");
string corePath = Path.GetFullPath(args[0]);
NativeLibrary.SetDllImportResolver(typeof(ProviderDraftStore).Assembly, (name, _, _) =>
    name == "viora_core" ? NativeLibrary.Load(corePath) : IntPtr.Zero);

var root = Directory.CreateTempSubdirectory("viora-server-drafts-");
try
{
    string file = Path.Combine(root.FullName, "drafts.bin");
    var store = new ProviderDraftStore(file);
    Check(store.Read().Count == 0 && !File.Exists(file), "first read must not write");
    var film = store.Save(null, DraftProvider.Emby, "  电影库 🐈  ");
    var series = store.Save(null, DraftProvider.Jellyfin, "剧集");
    Check(new ProviderDraftStore(file).Read().SequenceEqual([film, series]) && film.Label == "电影库 🐈",
          "trim, Unicode, persist isolated records in order");
    var renamed = store.Save(film, film.Provider, "客厅");
    Check(renamed.Id == film.Id && new ProviderDraftStore(file).Read().SequenceEqual([renamed, series]),
          "edit keeps same identity and unrelated row");
    byte[] before = File.ReadAllBytes(file);
    Reject<IOException>(() => store.Save(film, film.Provider, "旧窗口不覆盖"));
    Reject<ArgumentException>(() => store.Save(renamed, DraftProvider.FnOs, "不更改原类型"));
    Reject<ArgumentException>(() => store.Save(null, (DraftProvider)99, "未知类型"));
    Reject<ArgumentException>(() => store.Save(null, DraftProvider.Plex, "　 "));
    Reject<ArgumentException>(() => store.Save(null, DraftProvider.Plex, "甲\u0002乙"));
    Reject<ArgumentException>(() => store.Save(null, DraftProvider.Plex, new string('中', 86)));
    Reject<ArgumentException>(() => store.Save(null, DraftProvider.Plex, "孤立\uD800"));
    Check(ProviderDraftStore.Normalize(DraftProvider.Plex, new string('中', 85) + "a").Length == 86,
          "exact 256 Unicode bytes accepted");
    Check(File.ReadAllBytes(file).SequenceEqual(before), "failed mutations must keep previous file byte-identical");
    using (File.Open(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Reject<IOException>(() => store.Save(null, DraftProvider.FnOs, "禁止覆盖"));
    Check(File.ReadAllBytes(file).SequenceEqual(before), "competing writer leaves file intact");

    Reject<IOException>(() => store.Remove(film));
    using (File.Open(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Reject<IOException>(() => store.Remove(renamed));
    Check(File.ReadAllBytes(file).SequenceEqual(before), "stale or competing removal leaves file intact");
    store.Remove(renamed);
    Check(new ProviderDraftStore(file).Read().SequenceEqual([series]), "removal preserves the other row after reopening");
    Reject<IOException>(() => store.Remove(renamed));
    store.Remove(series);
    Check(new ProviderDraftStore(file).Read().Count == 0, "removal of last row persists an empty list");
    File.WriteAllBytes(file, before);

    byte[] unknown = (byte[])before.Clone();
    unknown[21] = 99;
    byte[] duplicate = (byte[])before.Clone();
    int firstBytes = BinaryPrimitives.ReadUInt16LittleEndian(duplicate.AsSpan(22, 2));
    duplicate.AsSpan(5, 16).CopyTo(duplicate.AsSpan(24 + firstBytes, 16));
    foreach (var damaged in new[] { before[..^1], [.. before, 0], unknown, duplicate })
    {
        File.WriteAllBytes(file, damaged);
        Reject<Exception>(() => store.Read(), e => e is InvalidDataException or EndOfStreamException);
        Reject<Exception>(() => store.Save(null, DraftProvider.Plex, "不可覆盖损坏库"),
            e => e is InvalidDataException or EndOfStreamException);
        Reject<Exception>(() => store.Remove(renamed), e => e is InvalidDataException or EndOfStreamException);
        Check(File.ReadAllBytes(file).SequenceEqual(damaged), "corrupt data must not be silently replaced");
    }
    File.WriteAllBytes(file, before);
    for (int i = store.Read().Count; i < ProviderDraftStore.Capacity; i++)
        store.Save(null, DraftProvider.FnOs, $"草稿 {i}");
    Reject<IOException>(() => store.Save(null, DraftProvider.Emby, "超限"));
    Check(store.Read().Count == ProviderDraftStore.Capacity, "cap cannot truncate existing drafts");
}
finally { root.Delete(recursive: true); }
Console.WriteLine("Native server drafts: Rust validation, same-ID edit, remove, reopen, UTF-8, stale writer, corrupt storage and capacity passed.");

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}

static void Reject<T>(Action action, Func<T, bool>? filter = null) where T : Exception
{
    try { action(); }
    catch (T error) when (filter is null || filter(error)) { return; }
    throw new InvalidOperationException($"Invalid draft operation was not rejected as {typeof(T).Name}.");
}
