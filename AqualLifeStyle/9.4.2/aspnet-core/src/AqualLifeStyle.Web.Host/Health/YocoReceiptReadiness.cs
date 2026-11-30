using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Abp.Dependency;
using AqualLifeStyle.Configuration;
using AqualLifeStyle.Payments.Yoco;
using Microsoft.Extensions.Configuration;

namespace AqualLifeStyle.Web.Host.Health
{
    public sealed class YocoReceiptReadinessResult
    {
        public YocoReceiptReadinessResult(string assemblySha256, int appliedMigrationCount)
        {
            AssemblySha256 = assemblySha256;
            AppliedMigrationCount = appliedMigrationCount;
        }

        public string AssemblySha256 { get; }
        public int AppliedMigrationCount { get; }
    }

    public interface IYocoReceiptReadiness
    {
        Task<YocoReceiptReadinessResult> ReadAsync(string expectedAssemblySha256 = null);
    }

    public sealed class YocoReceiptReadiness : IYocoReceiptReadiness, ITransientDependency
    {
        private readonly IYocoCutoverStore store;
        private readonly IYocoWebhookSignatureVerifier verifier;
        private readonly IConfiguration configuration;
        // Hash the actual compiled entry assembly once, never an environment claim.
        private static readonly Lazy<string> entryDigest = new Lazy<string>(() =>
            ComputeAssemblySha256(Assembly.GetEntryAssembly()?.Location));

        public static string ComputeAssemblySha256(string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath))
                throw new InvalidOperationException("YOCO_RECEIVER_ASSEMBLY_LOCATION_UNAVAILABLE");
            using (var stream = File.OpenRead(assemblyPath))
                return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        public YocoReceiptReadiness(IYocoCutoverStore store, IYocoWebhookSignatureVerifier verifier, IConfiguration configuration)
        { this.store = store; this.verifier = verifier; this.configuration = configuration; }

        public async Task<YocoReceiptReadinessResult> ReadAsync(string expectedAssemblySha256 = null)
        {
            try
            {
                var actualAssemblySha256 = entryDigest.Value;
                if (!YocoCutoverOptions.IsM57M60Receiver || !new YocoCutoverOptions(configuration).Enabled ||
                    !verifier.IsConfigured || (expectedAssemblySha256 != null &&
                        !string.Equals(expectedAssemblySha256, actualAssemblySha256, StringComparison.OrdinalIgnoreCase)))
                    return null;
                var snapshot = await store.ReadVerifiedSnapshotAsync();
                var count = snapshot?.AppliedMigrationCount;
                return count >= 57 && count <= 60
                    ? new YocoReceiptReadinessResult(actualAssemblySha256, count.Value)
                    : null;
            }
            catch { return null; }
        }
    }
}
