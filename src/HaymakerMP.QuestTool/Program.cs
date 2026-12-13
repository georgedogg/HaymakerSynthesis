// Developer tool: patch and sign a Quest APK, or check a signature.
//   questtool patch <in.apk> <out.apk> <key.pfx> <entry=file>... [-<entry>]...
//   questtool verify <apk>
using HaymakerMP.Quest;

if (args.Length >= 2 && args[0] == "verify")
{
    bool ok = ApkSigner.Verify(args[1], out var detail);
    Console.WriteLine(detail);
    return ok ? 0 : 1;
}
if (args.Length >= 4 && args[0] == "patch")
{
    var replace = new Dictionary<string, byte[]>();
    var remove = new List<string>();
    foreach (var a in args.Skip(4))
    {
        if (a.StartsWith('-')) { remove.Add(a[1..]); continue; }
        int eq = a.IndexOf('=');
        replace[a[..eq]] = File.ReadAllBytes(a[(eq + 1)..]);
    }
    string tmp = args[2] + ".unsigned";
    ApkPatcher.Patch(args[1], tmp, replace, remove, Console.WriteLine);
    var cert = ApkSigner.LoadOrCreateKey(args[3]);
    ApkSigner.Sign(tmp, args[2], cert);
    File.Delete(tmp);
    bool ok = ApkSigner.Verify(args[2], out var detail);
    Console.WriteLine($"{args[2]}: {detail}");
    return ok ? 0 : 1;
}
Console.WriteLine("usage: questtool patch <in.apk> <out.apk> <key.pfx> <entry=file>... [-entry]... | verify <apk>");
return 2;
