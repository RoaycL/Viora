#!/usr/bin/env dotnet
#:include ../ProviderDraftStore.cs
#:include ../ProviderDraftStore.PrimaryLine.cs
#:include ../DraftAddress.cs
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
    // First product line is independent of VPD1: genuine old editors preserve the
    // same row GUID while changing its name. A stale editor must not resurrect it.
    byte[] untouched = File.ReadAllBytes(file);
    string lineFile = file + "." + renamed.Id.ToString("N") + ".line";
    Check(store.ReadLine(renamed) == null && !File.Exists(lineFile), "old profile has no route; reads don't migrate it");
    var lan = new DraftLine("客厅", "http://127.0.0.1:8096");
    store.SaveLine(renamed, null, lan);
    Check(new ProviderDraftStore(file).ReadLine(renamed) == lan &&
        File.ReadAllBytes(file).SequenceEqual(untouched), "offline loopback route survives reopen without touching VPD1");
    var oldEdit = store.Save(renamed, renamed.Provider, "旧版仍可改名");
    Check(store.ReadLine(oldEdit) == lan, "VPD1 rename preserved line ownership");
    Reject<IOException>(() => store.SaveLine(renamed, lan, null));
    renamed = store.Save(oldEdit, oldEdit.Provider, "客厅");
    var tls = new DraftLine("外网", "https://media.example.invalid/reverse");
    store.SaveLine(renamed, lan, new("外网", "HTTPS://MEDIA.EXAMPLE.INVALID:443/reverse/"));
    Check(store.ReadLine(renamed) == tls, "canonical HTTPS reverse-proxy address");
    Reject<IOException>(() => store.SaveLine(renamed, lan, null));
    Reject<IOException>(() => store.Remove(renamed)); // stale confirmation omitted the configured line
    foreach (string invalid in new[] { "http://example.invalid:8096", "http://8.8.8.8", "http://192.168.1.9?x=1", "https://user@media.example.invalid", "https://media.example.invalid/a/../z" })
        Reject<InvalidServerAddress>(() => store.SaveLine(renamed, tls, new("主线路", invalid)));
    using (File.Open(file + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Reject<IOException>(() => store.SaveLine(renamed, tls, null));
    Check(store.ReadLine(renamed) == tls && File.ReadAllBytes(file).SequenceEqual(untouched), "competing or invalid edits modify neither record");
    byte[] good = File.ReadAllBytes(lineFile);
    string other = file + "." + series.Id.ToString("N") + ".line";
    File.WriteAllBytes(other, good);
    Reject<InvalidDataException>(() => store.ReadLine(series));
    Reject<InvalidDataException>(() => store.SaveLine(series, null, lan));
    Check(File.ReadAllBytes(other).SequenceEqual(good), "foreign-owner sidecar rejected, not overwritten");
    File.Delete(other);
    File.WriteAllBytes(lineFile, new byte[4097]);
    Reject<InvalidDataException>(() => store.SaveLine(renamed, tls, null));
    Check(File.ReadAllBytes(lineFile).Length == 4097 && File.ReadAllBytes(file).SequenceEqual(untouched), "damaged sidecar and index fail closed");
    File.WriteAllBytes(lineFile, good);
    store.SaveLine(renamed, tls, null);
    Check(store.ReadLine(renamed) == null && !File.Exists(lineFile) && File.ReadAllBytes(file).SequenceEqual(untouched), "explicit clear never rewrites index");
    // Normal deletion requires one confirmation of the exact draft + line,
    // leaves other entries alone, and does not rewrite VPD1 into another format.
    string lifePath = Path.Combine(root.FullName, "lifecycle-v1.bin");
    var owned = new ProviderDraftStore(lifePath);
    var chosen = owned.Save(null, DraftProvider.Jellyfin, "同名");
    var keep = owned.Save(null, DraftProvider.Emby, "同名");
    owned.SaveLine(chosen, null, lan);
    owned.SaveLine(keep, null, tls);
    string chosenFile = lifePath + "." + chosen.Id.ToString("N") + ".line";
    string keepFile = lifePath + "." + keep.Id.ToString("N") + ".line";
    byte[] keepBytes = File.ReadAllBytes(keepFile), preDeleteIndex = File.ReadAllBytes(lifePath);
    byte[] oldLine = File.ReadAllBytes(chosenFile);
    var confirmed = owned.ReadRemovalLine(chosen);
    Check(confirmed == lan, "exact route in deletion snapshot");
    owned.SaveLine(chosen, lan, tls);
    Reject<IOException>(() => owned.Remove(chosen, confirmed));
    Check(owned.Read().Count == 2 && owned.ReadLine(chosen) == tls, "changed route requires fresh confirmation");
    owned.SaveLine(chosen, tls, lan);
    File.WriteAllBytes(chosenFile, keepBytes);
    Reject<InvalidDataException>(() => owned.Remove(chosen, confirmed));
    Check(File.ReadAllBytes(lifePath).SequenceEqual(preDeleteIndex), "foreign route leaves index untouched");
    File.WriteAllBytes(chosenFile, oldLine);
    Check(owned.Remove(chosen, confirmed) == null && !File.Exists(chosenFile) &&
        owned.Read().SequenceEqual([keep]) && File.ReadAllBytes(keepFile).SequenceEqual(keepBytes),
        "single confirmation removes exact row+route only");
    byte[] afterDeleteIndex = File.ReadAllBytes(lifePath);

    // Same display name AND provider; move must use identity, never display text.
    var orderPath = Path.Combine(root.FullName, "order.bin");
    var order = new ProviderDraftStore(orderPath);
    var one = order.Save(null, DraftProvider.Emby, "重复");
    var two = order.Save(null, DraftProvider.Emby, "重复");
    var three = order.Save(null, DraftProvider.Jellyfin, "第三");
    order.SaveLine(two, null, lan);
    var lineBytes = File.ReadAllBytes(orderPath + "." + two.Id.ToString("N") + ".line");
    var firstOrder = File.ReadAllBytes(orderPath);
    order.MoveAdjacent(two, one, -1);
    Check(new ProviderDraftStore(orderPath).Read().SequenceEqual([two, one, three]), "identical drafts move and reopen by ID");
    var alternateOrder = File.ReadAllBytes(orderPath);
    Reject<IOException>(() => order.MoveAdjacent(two, one, -1));
    Reject<IOException>(() => order.MoveAdjacent(two, three, 1));
    Reject<ArgumentOutOfRangeException>(() => order.MoveAdjacent(one, two, 0));
    using (File.Open(orderPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Reject<IOException>(() => order.MoveAdjacent(two, one, 1));
    Check(File.ReadAllBytes(orderPath).SequenceEqual(alternateOrder), "stale pair, invalid direction or lock must not write");
    order.MoveAdjacent(two, one, 1);
    Check(File.ReadAllBytes(orderPath).SequenceEqual(firstOrder), "roundtrip preserves exact old VPD1 bytes");
    var thirdEdit = order.Save(three, three.Provider, "来自另一窗口");
    order.MoveAdjacent(two, one, -1);
    var concurrent = File.ReadAllBytes(orderPath);
    Reject<IOException>(() => order.MoveAdjacent(one, three, 1)); // neighbour label changed
    Reject<IOException>(() => order.MoveAdjacent(three, one, -1)); // source label changed
    Check(order.Read().SequenceEqual([two, one, thirdEdit]) && concurrent.SequenceEqual(File.ReadAllBytes(orderPath)),
        "unrelated edit preserved, changed source/neighbour rejected");
    Check(order.ReadLine(two) == lan && lineBytes.SequenceEqual(File.ReadAllBytes(orderPath + "." + two.Id.ToString("N") + ".line")),
        "sidecar bytes and owner independent of order");

    // An older VPD1 preview never knew the line file. Its deletion must not
    // attach old addresses by name, and no background scan erases old sidecars.
    File.WriteAllBytes(chosenFile, oldLine);
    var sameName = owned.Save(null, chosen.Provider, chosen.Label);
    Check(sameName.Id != chosen.Id && owned.ReadLine(sameName) == null &&
        File.ReadAllBytes(chosenFile).SequenceEqual(oldLine), "old orphan not inherited by a fresh same-name draft or automatically deleted");
    owned.Remove(sameName);
    File.WriteAllBytes(lifePath, preDeleteIndex);
    Check(owned.ReadLine(chosen) == lan, "restoring the exact old identity can restore its matching residual line");

    // Real Windows share denial after the index commit. Retrying never deletes
    // a changed/rebound file, never follows name and refuses a restored owner.
    if (OperatingSystem.IsWindows())
    {
        Action? retry;
        using (File.Open(chosenFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            retry = owned.Remove(chosen, owned.ReadRemovalLine(chosen));
            Check(retry != null && owned.Read().SequenceEqual([keep]) &&
                File.ReadAllBytes(chosenFile).SequenceEqual(oldLine), "partial = row gone, route retained");
            Reject<IOException>(() => retry!());
        }
        File.WriteAllBytes(lifePath, preDeleteIndex);
        Reject<IOException>(() => retry!());
        Check(owned.ReadLine(chosen) == lan, "retry refuses restored GUID");
        File.WriteAllBytes(lifePath, afterDeleteIndex);
        File.WriteAllBytes(chosenFile, keepBytes);
        Reject<InvalidDataException>(() => retry!());
        Check(File.ReadAllBytes(chosenFile).SequenceEqual(keepBytes), "retry refuses foreign contents");
        File.WriteAllBytes(chosenFile, oldLine);
        retry!();
        Check(!File.Exists(chosenFile) && File.ReadAllBytes(keepFile).SequenceEqual(keepBytes) &&
            File.ReadAllBytes(lifePath).SequenceEqual(afterDeleteIndex), "specific retry leaves sibling and index untouched");
    }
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
Console.WriteLine("Native server drafts: primary-line compatibility, one-confirmation removal, partial-failure retry, restore rules, Rust validation, UTF-8, stale writer and capacity passed.");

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
