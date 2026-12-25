using System.Globalization;
using Aes67MimoReference;

static int[] ParseInts(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();

if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
{
    Console.WriteLine("Aes67MimoReference — CPU/Vulkan reference for the AES67 16x16 zero-phase FIR lookahead design");
    Console.WriteLine("Usage:");
    Console.WriteLine("  selftest [--quick]             Numerical, routing, Q-batching, FFT-size and timeline tests");
    Console.WriteLine("  bench [options]                Full 160M-tap Vulkan benchmark");
    Console.WriteLine("    --p 4096,8192,32768          FFT partition sizes (default 4096,8192,32768)");
    Console.WriteLine("    --q 1,2,4,8                  Output-block batch sizes (default 1,2,4,8)");
    Console.WriteLine("    --length 625001              Taps per path (default 625001)");
    Console.WriteLine("    --batches N --warmup N       Measured and warmup batches");
    Console.WriteLine("    --device NAME                Substring of Vulkan device name");
    Console.WriteLine("    --csv PATH                   Append benchmark rows to CSV");
    Console.WriteLine("  device                         Print the selected Vulkan device");
    Console.WriteLine("  verify-full [--p P --q Q --length L]  Compare one full-scale steady-state block with a float64 CPU oracle");
    Console.WriteLine("  plan [--length L]              Print exact prefill, EOF-tail and host-ring timeline figures");
    return 0;
}

string command = args[0];
if (command == "selftest")
{
    bool quick = args.Contains("--quick");
    var suite = new SelfTestSuite();
    suite.RunAll(includeLarge: !quick);
    return 0;
}
if (command == "device")
{
    using var ctx = VulkanContext.Create(null, verbose: true);
    Console.WriteLine($"Chosen: {ctx.DeviceName} ({ctx.DeviceType}) API={ctx.ApiVersion} computeFamily={ctx.QueueFamilyIndex}");
    return 0;
}
if (command == "bench")
{
    int[] ps = [4096, 8192, 32768];
    int[] qs = [1, 2, 4, 8];
    int length = 625001, batches = 16, warmup = 2;
    string? device = null, csv = null;
    uint seed = 0x5EED1234U;
    for (int i = 1; i < args.Length; i++)
    {
        string a = args[i];
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
        switch (a)
        {
            case "--p": ps = ParseInts(Next()); break;
            case "--q": qs = ParseInts(Next()); break;
            case "--length": length = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--batches": batches = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--warmup": warmup = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--device": device = Next(); break;
            case "--csv": csv = Next(); break;
            case "--seed": seed = uint.Parse(Next(), CultureInfo.InvariantCulture); break;
            default: throw new ArgumentException($"Unknown bench option: {a}");
        }
    }
    return BenchmarkRunner.Run(new BenchmarkOptions(ps, qs, length, warmup, batches, device, seed, csv));
}
if (command == "verify-full")
{
    int p = 4096, q = 8, length = 625001;
    uint seed = 0x5EED1234U;
    int? m0 = null;
    for (int i = 1; i < args.Length; i++)
    {
        string a = args[i];
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
        switch (a)
        {
            case "--p": p = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--q": q = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--length": length = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--seed": seed = uint.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--block": m0 = int.Parse(Next(), CultureInfo.InvariantCulture); break;
            default: throw new ArgumentException($"Unknown verify-full option: {a}");
        }
    }
    return FullScaleOracle.Run(p, q, length, seed, m0);
}
if (command == "plan")
{
    int length = 625001;
    for (int i = 1; i < args.Length; i++)
    {
        if (args[i] == "--length" && i + 1 < args.Length) length = int.Parse(args[++i], CultureInfo.InvariantCulture);
        else throw new ArgumentException($"Unknown plan option: {args[i]}");
    }
    TimelinePlanner.Print(length);
    return 0;
}
Console.Error.WriteLine($"Unknown command: {command}");
return 2;
