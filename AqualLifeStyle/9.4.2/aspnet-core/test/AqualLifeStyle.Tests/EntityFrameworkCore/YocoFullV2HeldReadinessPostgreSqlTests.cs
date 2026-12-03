using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AqualLifeStyle.Configuration;
using AqualLifeStyle.Domain.AQGreen;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Shouldly;
using Xunit;

namespace AqualLifeStyle.Tests.EntityFrameworkCore
{
    public sealed partial class AQGreenCleanStartPostgreSqlTests
    {
        [Fact]
        public async Task YocoFullV2M60Migration_HistoricalNormalRemainsReceiptOnlyAndSelectedAuthorityMustVerify()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "AqualLifeStyle.sln"))) root = root.Parent;
            root.ShouldNotBeNull();
            var directory = Path.Combine(root.FullName, "src", "AqualLifeStyle.Web.Host", "bin", "Release", "net8.0");
            await using var db = await _fixture.CreateDatabaseAsync();
            await using var connection = new NpgsqlConnection(db.ConnectionString());
            await connection.OpenAsync();
            await PrepareAsync(connection); await Apply55(connection);
            await using (var context = _fixture.CreateDbContext(connection))
                await context.GetService<IMigrator>().MigrateAsync();
            (await SqlAsync(connection, "SELECT count(*) FROM \"__EFMigrationsHistory\"")).ShouldBe(60L);
            await SeedReceiverOperators(connection);

            // A past activation receipt is retained history, not this host's authority.
            await new CutoverStore(_fixture, db.ConnectionString()).TransactAsync(state =>
            {
                var at = DateTime.UtcNow.AddDays(-2);
                state.Phase = "Normal";
                state.PhaseEvidence.Add(new()
                {
                    Phase = "Normal", OperatorUserId = 7, CommittedAtUtc = at,
                    D10Activation = new AQGreenD10ActivationReceipt
                    {
                        ContractVersion = AQGreenD10ActivationReceipt.Contract, TenantId = 1,
                        DecisionDigest = new string('a', 64), VerifiedAuthorityDigest = new string('b', 64),
                        ActivatedAtUtc = at, AuthorizationExpiresAtUtc = DateTime.UtcNow.AddHours(1)
                    }
                });
                return Task.FromResult(true);
            });

            async Task<object> BusinessState() => await SqlAsync(connection, """
                SELECT jsonb_build_array(
                  (SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM "EntryParticipations" t),
                  (SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM "AQGreenNetworkPlacements" t),
                  (SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM "EntryWeeklyCommissions" t),
                  (SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM "OnyxWeeklyCommissions" t),
                  (SELECT jsonb_agg(to_jsonb(t) ORDER BY "Id") FROM "AbpBackgroundJobs" t
                     WHERE "JobType"='Aqua.YocoCutover.ControlV1'))::text
                """);
            var before = await ProtectedDigestAsync(connection);
            var businessBefore = await BusinessState();

            using var redis = await AQGreenMigrationRollbackPostgreSqlTests.RecoveryRedis.StartAsync();
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Synthetic held FullV2", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddHours(1));
            var certificate = Convert.ToBase64String(cert.Export(X509ContentType.Pfx, "synthetic"));
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var config = new Dictionary<string, string>
            {
                ["Yoco__Mode"] = "live", ["Yoco__SecretKey"] = "sk_live_synthetic_not_a_real_credential"
            };

            async Task AssertHealth(ReceiverHost host, string payment, string readiness)
            {
                using var response = await client.GetAsync(host.Address + "/api/health");
                response.StatusCode.ShouldBe(HttpStatusCode.OK, host.Log);
                response.Headers.GetValues("X-Aqua-Yoco-Receiver").Single().ShouldBe("FullV2");
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                var health = json["result"] ?? json;
                health["paymentAvailability"].GetValue<string>().ShouldBe(payment);
                health["aqGreenOperationalReadiness"].GetValue<string>().ShouldBe(readiness);
                var capabilities = health["contractCapabilities"].AsArray().Select(x => x.GetValue<string>());
                capabilities.ShouldNotContain("aqgreen-flexible-joining-v1");
                capabilities.ShouldNotContain("programme-approval-queue-v1");
                capabilities.ShouldNotContain("direct-onyx-checkout-v1");
            }

            using (var host = await ReceiverHost.Start(directory, db.ConnectionString(), redis.Endpoint, certificate,
                true, client, operatorConfigured: false, cleanStartPending: true, environmentOverrides: config))
            {
                await host.Ready(client);
                await AssertHealth(host, "Held", "NotCommissioned");
                (await ProtectedDigestAsync(connection)).ShouldBe(before);
                (await BusinessState()).ShouldBe(businessBefore);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReceiverToken(3001, 1));
                foreach (var route in new[] { "ClubMemberProgrammeParticipation/CreateAQGreenJoiningCheckout",
                    "AdminProgrammeParticipation/ApproveProgrammeParticipation", "AdminCommission/Release" })
                {
                    using var denied = await client.PostAsync(host.Address + "/api/services/app/" + route,
                        new StringContent("{}", Encoding.UTF8, "application/json"));
                    denied.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, route);
                    (await denied.Content.ReadAsStringAsync()).ShouldContain("YOCO_CUTOVER_BUSINESS_WRITES_FENCED");
                }
                client.DefaultRequestHeaders.Authorization = null;
                var body = CutoverBody("live");
                (await ReceiverPost(client, host.Address, body, false)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
                (await ReceiverPost(client, host.Address, body, true)).StatusCode.ShouldBe(HttpStatusCode.OK);
                (await ReceiverPost(client, host.Address, body, true)).StatusCode.ShouldBe(HttpStatusCode.OK);
                await AssertHealth(host, "Held", "NotCommissioned");
            }

            config["App__AQGreenV2__Commissioning__Enabled"] = "true";
            foreach (var invalidPin in new[] { false, true })
            {
                if (invalidPin) // Selected but changed bytes must not become a receipt-only fallback.
                {
                    const string prefix = "App__AQGreenV2__Commissioning__";
                    config[prefix + "DecisionPath"] = PrivateOperatorJson.Scheme + "App:AQGreenV2:Commissioning:DecisionJsonBase64";
                    config[prefix + "VerifiedAuthorityPath"] = PrivateOperatorJson.Scheme + "App:AQGreenV2:Commissioning:VerifiedAuthorityJsonBase64";
                    config[prefix + "CleanStartEvidencePath"] = PrivateOperatorJson.Scheme + "App:AQGreenV2:Commissioning:CleanStartEvidenceJsonBase64";
                    config[prefix + "DecisionJsonBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}"));
                    config[prefix + "DecisionSha256"] = new string('0', 64);
                }
                using var host = await ReceiverHost.Start(directory, db.ConnectionString(), redis.Endpoint, certificate,
                    true, client, operatorConfigured: false, cleanStartPending: true, environmentOverrides: config);
                await host.Ready(client);
                await AssertHealth(host, "Unavailable", "Unavailable");
            }

            var stored = await new CutoverStore(_fixture, db.ConnectionString()).ReadVerifiedSnapshotAsync();
            stored.Phase.ShouldBe("Normal");
            stored.Events.Count.ShouldBe(1);
            stored.Events.Single().Status.ShouldBe("Pending");
            stored.Events.Single().RequiresReconciliation.ShouldBeTrue();
            (await ProtectedDigestAsync(connection)).ShouldBe(before);
            (await BusinessState()).ShouldBe(businessBefore);
        }
    }
}
