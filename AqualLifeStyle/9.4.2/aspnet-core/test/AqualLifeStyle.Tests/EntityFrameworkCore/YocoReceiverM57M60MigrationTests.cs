using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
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
        public async Task YocoM57M60ReceiverMigration_ActualPublishedArtifactStartsAtM57SurvivesM60RestartAndRemainsReceiptOnly()
        {
            var directory=Environment.GetEnvironmentVariable("YOCO_RECEIVER_M57_M60_ARTIFACT");
            if(string.IsNullOrWhiteSpace(directory)||!File.Exists(Path.Combine(directory,"AqualLifeStyle.Web.Host.dll")))
                throw new InvalidOperationException("Build the M57-M60 receiver with the YOCO_CUTOVER_M57_M60 constant and set YOCO_RECEIVER_M57_M60_ARTIFACT. This proof cannot be skipped.");
            await using var db=await _fixture.CreateDatabaseAsync();await using var c=new NpgsqlConnection(db.ConnectionString());await c.OpenAsync();
            await PrepareAsync(c);await Apply55(c);
            await using(var migrationContext=_fixture.CreateDbContext(c))
                await migrationContext.GetService<IMigrator>().MigrateAsync("20261125202325_UseLiveEntryParticipationUniqueIndex");
            Convert.ToInt64(await SqlAsync(c,"SELECT count(*) FROM \"__EFMigrationsHistory\"")).ShouldBe(57);
            var before=await ProtectedDigestAsync(c);
            using var redis=await AQGreenMigrationRollbackPostgreSqlTests.RecoveryRedis.StartAsync();
            using var rsa=RSA.Create(2048);var request=new CertificateRequest("CN=Synthetic M57-M60 receiver",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var cert=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddHours(1));
            var cert64=Convert.ToBase64String(cert.Export(X509ContentType.Pfx,"synthetic"));
            using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(15)};var body=CutoverBody();
            using(var host=await ReceiverHost.Start(directory,db.ConnectionString(),redis.Endpoint,cert64,true,client,operatorConfigured:false))
            {
                await host.Ready(client);
                var health=await client.GetAsync(host.Address+"/api/health");
                health.StatusCode.ShouldBe(HttpStatusCode.OK,host.Log);
                health.Headers.GetValues("X-Aqua-Yoco-Receiver").Single().ShouldBe("M57-M60");
                (await health.Content.ReadAsStringAsync()).ShouldContain("\"paymentAvailability\":\"Held\"");
                (await ReceiverPost(client,host.Address,body,false)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
                (await ReceiverPost(client,host.Address,body,true)).StatusCode.ShouldBe(HttpStatusCode.OK,host.Log);
                (await ReceiverPost(client,host.Address,body,true)).StatusCode.ShouldBe(HttpStatusCode.OK);
                Convert.ToInt64(await SqlAsync(c,"SELECT count(*) FROM \"AbpBackgroundJobs\" WHERE \"JobType\"='Aqua.YocoCutover.ManualHeldEventV1'")).ShouldBe(1);
                var fenced=await client.PostAsync(host.Address+"/api/services/app/Account/Register",new StringContent("{}",Encoding.UTF8,"application/json"));
                fenced.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                fenced.Headers.GetValues("X-Aqua-Yoco-Receiver").Single().ShouldBe("M57-M60");
                (await client.GetAsync(host.Address+"/api/deployment-readiness?expectedReceiverSha256="+new string('0',64)))
                    .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
                (await ProtectedDigestAsync(c)).ShouldBe(before);
                host.Kill();
            }
            await using(var migrationContext=_fixture.CreateDbContext(c))
                await migrationContext.GetService<IMigrator>().MigrateAsync();
            Convert.ToInt64(await SqlAsync(c,"SELECT count(*) FROM \"__EFMigrationsHistory\"")).ShouldBe(60);
            using(var host=await ReceiverHost.Start(directory,db.ConnectionString(),redis.Endpoint,cert64,true,client,operatorConfigured:false))
            {
                await host.Ready(client);
                (await client.GetAsync(host.Address+"/api/health")).Headers.GetValues("X-Aqua-Yoco-Receiver").Single().ShouldBe("M57-M60");
                (await ReceiverPost(client,host.Address,body,true)).StatusCode.ShouldBe(HttpStatusCode.OK,host.Log);
                Convert.ToInt64(await SqlAsync(c,"SELECT count(*) FROM \"AbpBackgroundJobs\" WHERE \"JobType\"='Aqua.YocoCutover.ManualHeldEventV1'")).ShouldBe(1);
                (await ProtectedDigestAsync(c)).ShouldBe(before);
            }
        }

        [Fact]
        public async Task YocoM57M60ReceiverMigration_ActualPublishedArtifactFailsClosedBelowM57WithOperatorOrWhenDisabled()
        {
            var directory=Environment.GetEnvironmentVariable("YOCO_RECEIVER_M57_M60_ARTIFACT");
            if(string.IsNullOrWhiteSpace(directory)||!File.Exists(Path.Combine(directory,"AqualLifeStyle.Web.Host.dll")))
                throw new InvalidOperationException("Build the M57-M60 receiver with the YOCO_CUTOVER_M57_M60 constant and set YOCO_RECEIVER_M57_M60_ARTIFACT. This proof cannot be skipped.");
            using var redis=await AQGreenMigrationRollbackPostgreSqlTests.RecoveryRedis.StartAsync();
            using var rsa=RSA.Create(2048);var request=new CertificateRequest("CN=Synthetic M57-M60 receiver",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var cert=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddHours(1));
            var cert64=Convert.ToBase64String(cert.Export(X509ContentType.Pfx,"synthetic"));
            using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(15)};
            await using(var m56db=await _fixture.CreateDatabaseAsync())
            await using(var m56=new NpgsqlConnection(m56db.ConnectionString()))
            {
                await m56.OpenAsync();await PrepareAsync(m56);await Apply55(m56);
                await using(var migrationContext=_fixture.CreateDbContext(m56))
                    await migrationContext.GetService<IMigrator>().MigrateAsync("20261115113914_AddAQGreenIndependentRootRequests");
                Convert.ToInt64(await SqlAsync(m56,"SELECT count(*) FROM \"__EFMigrationsHistory\"")).ShouldBe(56);
                using var host=await ReceiverHost.Start(directory,m56db.ConnectionString(),redis.Endpoint,cert64,true,client,operatorConfigured:false);
                await host.Exited();host.ExitCode.ShouldNotBe(0);host.Log.ShouldContain("YOCO_CUTOVER_SCHEMA_NOT_SUPPORTED");
            }
            await using var db=await _fixture.CreateDatabaseAsync();await using var c=new NpgsqlConnection(db.ConnectionString());
            await c.OpenAsync();await PrepareAsync(c);await Apply55(c);
            await using(var migrationContext=_fixture.CreateDbContext(c))
                await migrationContext.GetService<IMigrator>().MigrateAsync("20261125202325_UseLiveEntryParticipationUniqueIndex");
            using(var host=await ReceiverHost.Start(directory,db.ConnectionString(),redis.Endpoint,cert64,true,client,operatorConfigured:true))
            { await host.Exited();host.ExitCode.ShouldNotBe(0);host.Log.ShouldContain("YOCO_M57_M60_RECEIVER_MUST_REMAIN_UNPINNED_AND_HELD"); }
            using(var host=await ReceiverHost.Start(directory,db.ConnectionString(),redis.Endpoint,cert64,false,client,operatorConfigured:false))
            { await host.Exited();host.ExitCode.ShouldNotBe(0);host.Log.ShouldContain("YOCO_RECEIVER_MUST_REMAIN_ENABLED"); }
        }
    }
}
