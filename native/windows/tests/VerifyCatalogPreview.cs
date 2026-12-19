#!/usr/bin/env dotnet
#:include ../CatalogPreview.cs
using Viora.WinUI;

const string good = "VkNTMQAAAH77UlW84MpQG4w3gH9CggmZYCQtQlCQS5kDdlenHUpVLQBAOWY1OWE3MWQxMzk3M2M1YjM5YWU2YzI4MDllZGZhYWNkZmMyYmM0MDEzMTc1NmQ4YzY1ODgzYjA2NzllZTM3NAAAAAIAA29uZQAN55S15b2xIO2gvO2+rAAFTW92aWUAA3R3bwAORml4dHVyZSBTZXJpZXMABlNlcmllcw==";
const string empty = "VkNTMQAAAEYIVPtwfLr0/b7GJ+4eDMDKiB7bmspqQQVCGESfWDRWXQBAOWY1OWE3MWQxMzk3M2M1YjM5YWU2YzI4MDllZGZhYWNkZmMyYmM0MDEzMTc1NmQ4YzY1ODgzYjA2NzllZTM3NAAAAAA=";
string directory = Directory.CreateTempSubdirectory("viora-synthetic-catalog-").FullName;
try
{
    var scope = CatalogPreview.Scope;
    var original = Path.Combine(directory, CatalogPreview.ScopeKey(scope) + ".v1");
    Assert(CatalogPreview.Read(directory, scope).Status == CatalogPreview.State.Missing, "missing catalog");
    byte[] bytes = Convert.FromBase64String(good);
    File.WriteAllBytes(original, bytes);
    var content = CatalogPreview.Read(directory, scope);
    Assert(content.Status == CatalogPreview.State.Ready && content.Total == 2, "Java snapshot rejected");
    Assert(content.Rows[0].Title == "电影 🎬" && content.Rows[1].Kind == "Series", "modified UTF/order mismatch");
    var movie = content.Rows[0];
    byte[] clip = File.ReadAllBytes(Path.Combine("native", "fixtures", "media", "loopback.mp4"));
    using (var input = new MemoryStream(clip, writable: false))
        Assert(CatalogPreview.ReadSample(movie, "1", input).SequenceEqual(clip), "built-in sample rejected");
    void Reject(CatalogPreview.Row row, string? flag, byte[]? media)
    {
        using var stream = media is null ? null : new MemoryStream(media, writable: false);
        try { CatalogPreview.ReadSample(row, flag, stream); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted a non-fixture playback request.");
    }
    Reject(movie, null, clip);
    Reject(movie, "true", clip);
    Reject(content.Rows[1], "1", clip);
    Reject(movie with { Kind = "Series" }, "1", clip);
    Reject(movie with { Id = "../one" }, "1", clip);
    Reject(movie with { Title = "https://example.invalid/" }, "1", clip);
    Reject(movie, "1", null);
    Reject(movie, "1", clip[..^1]);
    clip[^1] ^= 1;
    Reject(movie, "1", clip);
    var other = Path.Combine(directory, CatalogPreview.ScopeKey("other") + ".v1");
    File.Copy(original, other);
    Assert(CatalogPreview.Read(directory, "other").Status == CatalogPreview.State.Unreadable, "cross-scope leak");
    bytes[^1] ^= 1;
    File.WriteAllBytes(original, bytes);
    Assert(CatalogPreview.Read(directory, scope).Status == CatalogPreview.State.Unreadable, "corrupt checksum");
    File.WriteAllBytes(original, bytes[..20]);
    Assert(CatalogPreview.Read(directory, scope).Status == CatalogPreview.State.Unreadable, "truncation");
    File.WriteAllBytes(original, Convert.FromBase64String(empty));
    var zero = CatalogPreview.Read(directory, scope);
    Assert(zero.Status == CatalogPreview.State.Ready && zero.Total == 0, "confirmed empty catalog");
    Console.WriteLine("Windows catalog reader: Java fixture/Unicode, sample allowlist/digest, missing, empty, corrupt, truncated, wrong scope passed.");
}
finally { Directory.Delete(directory, recursive: true); }

static void Assert(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}
