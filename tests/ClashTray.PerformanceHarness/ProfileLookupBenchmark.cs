using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.PerformanceHarness;

internal static class ProfileLookupBenchmark
{
    private const string SampleSubscription = "https://subscription.invalid/sample";

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayPerformanceHarness", Guid.NewGuid().ToString("N"));
        try
        {
            foreach (int count in new[] { 1, 32, 512 })
            {
                AppPaths paths = new(Path.Combine(root, count.ToString(CultureInfo.InvariantCulture)), Path.Combine(root, "program"));
                ConfigurationStore store = new(paths);
                string id = string.Empty;
                for (int i = 1; i <= count; i++)
                {
                    id = i.ToString("x16", CultureInfo.InvariantCulture);
                    string path = Path.Combine(paths.ConfigurationsRoot, $"{id}.yaml");
                    await File.WriteAllTextAsync(path, "rules: []\n");
                    string? protectedUri = i == count ? WindowsDataProtection.ProtectString(SampleSubscription) : null;
                    await File.WriteAllBytesAsync(Path.Combine(paths.ConfigurationsRoot, $"{id}.json"),
                        JsonSerializer.SerializeToUtf8Bytes(new { id, name = $"Profile {i}", path, subscriptionUriProtected = protectedUri }));
                }

                await MeasureAsync(store, count, id, expectedId: id);
                await MeasureAsync(store, count, "ffffffffffffffff", expectedId: null);
            }
        }
        finally
        {
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }

    private static async Task MeasureAsync(ConfigurationStore store, int count, string id, string? expectedId)
    {
        (string Name, Func<Task<ConfigurationProfile?>> Read)[] variants =
        [
            ("scan", async () => (await store.ListAsync()).FirstOrDefault(profile =>
                string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))),
            ("locked", () => store.ReadAndMigrateLegacyMetadataAsync(id, CancellationToken.None)),
            ("find", () => store.FindAsync(id))
        ];
        const int samples = 9;
        const int repetitions = 4;
        string? expectedSubscription = expectedId is null ? null : SampleSubscription;
        double[][] elapsed = variants.Select(_ => new double[samples]).ToArray();
        for (int round = -3; round < samples; round++)
        {
            for (int position = 0; position < variants.Length; position++)
            {
                int index = (round + 3 + position) % variants.Length;
                long started = Stopwatch.GetTimestamp();
                for (int i = 0; i < repetitions; i++)
                {
                    ConfigurationProfile? profile = await variants[index].Read();
                    if (profile?.Id != expectedId || profile?.SubscriptionUri?.OriginalString != expectedSubscription)
                    {
                        throw new InvalidOperationException("Profile lookup returned different data.");
                    }
                }
                if (round >= 0) { elapsed[index][round] = Stopwatch.GetElapsedTime(started).TotalMicroseconds / repetitions; }
            }
        }

        for (int variant = 0; variant < variants.Length; variant++)
        {
            double[] sorted = elapsed[variant];
            Array.Sort(sorted);
            Console.WriteLine(FormattableString.Invariant(
                $"profiles={count} hit={expectedId is not null} variant={variants[variant].Name} median_us={sorted[samples / 2]:F2} max_us={sorted[^1]:F2}"));
        }
    }
}
