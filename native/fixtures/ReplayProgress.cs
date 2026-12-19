// Console adapter for the production Windows policy, not a WinUI simulation.
using Viora.WinUI;

var opens = new Dictionary<int, PlaybackProgress>();
while (Console.ReadLine() is { } line)
{
    var fields = line.Split(' ');
    var op = fields[0];
    if (op == "target" || op == "resume")
    {
        long a = long.Parse(fields[1]), b = long.Parse(fields[2]), c = long.Parse(fields[3]);
        long result = op == "target"
            ? SeekPosition.TargetMs(a, b, c < 0 ? null : c)
            : PlaybackProgress.ResumePosition(a, b, c == 1);
        Console.WriteLine($"{op} {result}");
        continue;
    }

    int id = int.Parse(fields[1]);
    long ms = fields.Length > 2 ? long.Parse(fields[2]) : 0;
    if (op == "open")
    {
        opens.Add(id, new PlaybackProgress(ms));
        continue;
    }

    // Keep retired objects alive to deliver callbacks captured before disposal.
    var session = opens[id];
    switch (op)
    {
        case "playing": session.Playing(); break;
        case "sample": session.Sample(ms); break;
        case "seek": session.Seek(ms); break;
        case "stop":
        case "ended":
            if (op == "stop") session.Sample(ms);
            if (session.Finish(op == "ended" ? ms : null) is long snapshot)
                Console.WriteLine($"save {id} {snapshot}");
            break;
        default: throw new InvalidDataException(op);
    }
}
