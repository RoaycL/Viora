#!/usr/bin/env dotnet
#:include ../SeekPosition.cs
#:property PublishAot=false
using System.Text.Json;
using Viora.WinUI;

using var data = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var cases = data.RootElement.GetProperty("cases").GetProperty("seekAndReport");
var input = cases.GetProperty("input");
var expected = cases.GetProperty("expected");
if (input.GetArrayLength() == 0 || input.GetArrayLength() != expected.GetArrayLength())
    throw new InvalidDataException("Missing seek vectors or mismatched results.");

for (var i = 0; i < input.GetArrayLength(); i++)
{
    var row = input[i];
    long target = SeekPosition.TargetMs(row.GetProperty("baseMs").GetInt64(),
        row.GetProperty("deltaMs").GetInt64(), row.GetProperty("durationMs").Deserialize<long?>());
    if (target != expected[i].GetProperty("positionMs").GetInt64())
        throw new InvalidDataException($"Seek vector {i} failed: got {target} ms.");
}
if (SeekPosition.TargetMs(10_000, 10_000, 20_000) != 20_000)
    throw new InvalidDataException("An exact-end seek is not an overshoot.");
if (SeekPosition.TargetMs(long.MaxValue, 10_000, -1) != long.MaxValue ||
    SeekPosition.TargetMs(-1, 10_000, null) != 10_000 ||
    SeekPosition.TargetMs(100, 10_000, 0) != 0 ||
    SeekPosition.TargetMs(100, long.MinValue, 15_000) != 0)
    throw new InvalidDataException("Extreme or unknown target did not remain in range.");
Console.WriteLine($"Seek passed: {input.GetArrayLength()} shared vectors + exact end + 4 extreme targets.");
