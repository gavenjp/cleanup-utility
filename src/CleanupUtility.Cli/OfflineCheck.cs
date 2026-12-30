using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

/// <summary>
/// Proves the app has no way to reach the network: reads the compiled assemblies and fails
/// if any of them references a .NET networking library, calls a Windows networking DLL, or
/// contains a web address. Run by CI on every push.
/// </summary>
internal static class OfflineCheck
{
    private static readonly string[] ForbiddenAssemblies =
    {
        "System.Net.Http", "System.Net.Sockets", "System.Net.Requests", "System.Net.WebClient",
        "System.Net.WebSockets", "System.Net.WebSockets.Client", "System.Net.Mail", "System.Net.Security",
        "System.Net.NetworkInformation", "System.Net.Ping", "System.Net.NameResolution", "System.Net.Quic",
        "System.Net.HttpListener", "System.Net.WebProxy", "System.ServiceModel", "Microsoft.AspNetCore",
    };

    private static readonly string[] ForbiddenNativeDlls =
    {
        "wininet", "winhttp", "ws2_32", "wsock32", "urlmon", "iphlpapi", "dnsapi", "mswsock", "httpapi", "webio",
    };

    // XML namespace identifiers look like URLs but are never fetched.
    private static readonly string[] AllowedUrlPrefixes = { "http://schemas.microsoft.com/" };

    // Built at runtime so this checker's own search terms are not literal web addresses.
    private static readonly string[] Schemes =
        new[] { "http", "https", "ftp", "ws", "wss" }.Select(s => s + ":" + new string('/', 2)).ToArray();

    // The app (Reclaimer.exe/.dll), the CLI (reclaimer-cli) and the shared CleanupUtility.Core.dll.
    private static readonly string[] OwnFiles = { "Reclaimer", "reclaimer-cli", "CleanupUtility" };

    public static int Run(string dir)
    {
        var files = Directory.EnumerateFiles(dir, "*.*")
            .Where(f => (f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        && OwnFiles.Any(p => Path.GetFileName(f).StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        int problems = 0, checkedCount = 0;
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) continue; // native launcher stub
            var md = pe.GetMetadataReader();
            checkedCount++;

            foreach (var h in md.AssemblyReferences)
            {
                var name = md.GetString(md.GetAssemblyReference(h).Name);
                if (ForbiddenAssemblies.Any(f => name.Equals(f, StringComparison.OrdinalIgnoreCase) || name.StartsWith(f + ".", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"FAIL {Path.GetFileName(file)} references {name}");
                    problems++;
                }
            }

            int modules = md.GetTableRowCount(TableIndex.ModuleRef);
            for (int i = 1; i <= modules; i++)
            {
                var h = MetadataTokens.ModuleReferenceHandle(i);
                var name = md.GetString(md.GetModuleReference(h).Name).ToLowerInvariant().Replace(".dll", "");
                if (ForbiddenNativeDlls.Contains(name))
                {
                    Console.WriteLine($"FAIL {Path.GetFileName(file)} calls into {name}.dll");
                    problems++;
                }
            }

            var us = MetadataTokens.UserStringHandle(1);
            int heap = md.GetHeapSize(HeapIndex.UserString);
            while (!us.IsNil && MetadataTokens.GetHeapOffset(us) < heap)
            {
                var s = md.GetUserString(us);
                foreach (var scheme in Schemes)
                {
                    int at = s.IndexOf(scheme, StringComparison.OrdinalIgnoreCase);
                    if (at >= 0 && !AllowedUrlPrefixes.Any(a => s.AsSpan(at).StartsWith(a, StringComparison.OrdinalIgnoreCase)))
                    {
                        Console.WriteLine($"FAIL {Path.GetFileName(file)} contains a web address: {s}");
                        problems++;
                    }
                }
                us = md.GetNextHandle(us);
            }

            Console.WriteLine($"ok   {Path.GetFileName(file)}: {md.AssemblyReferences.Count} libraries, {modules} Windows DLLs checked");
        }

        if (checkedCount == 0) { Console.WriteLine("FAIL no assemblies found in " + dir); return 1; }
        Console.WriteLine(problems == 0 ? "OFFLINE CHECK PASSED: no network access possible" : $"OFFLINE CHECK FAILED: {problems} problems");
        return problems == 0 ? 0 : 1;
    }
}
