internal sealed partial class GameRuntime
{
    internal string WideScreenFile => Path.Combine(client, "100Plugins", "us100_widescreen.ini");
}

internal readonly record struct WideScreenPreference(bool Enabled, bool Valid)
{
    internal static WideScreenPreference Read(string file)
    {
        ModImport.CheckParents(file);
        try
        {
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length is not (10 or 11 or 12)) return new(false, false);
            Span<byte> line = stackalloc byte[(int)source.Length];
            source.ReadExactly(line);
            if (line.SequenceEqual("WideMode=1"u8) || line.SequenceEqual("WideMode=1\n"u8) || line.SequenceEqual("WideMode=1\r\n"u8))
                return new(true, true);
            if (line.SequenceEqual("WideMode=0"u8) || line.SequenceEqual("WideMode=0\n"u8) || line.SequenceEqual("WideMode=0\r\n"u8))
                return new(false, true);
            return new(false, false);
        }
        catch (FileNotFoundException) { return new(true, true); }
    }
}
