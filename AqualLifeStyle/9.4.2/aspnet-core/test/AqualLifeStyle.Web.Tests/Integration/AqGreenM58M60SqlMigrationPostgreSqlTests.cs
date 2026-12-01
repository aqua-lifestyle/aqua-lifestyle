using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AqualLifeStyle.EntityFrameworkCore;
using AqualLifeStyle.Migrator;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace AqualLifeStyle.Web.Tests.Integration
{
    [CollectionDefinition("AQGreen M58-M60 SQL migrations", DisableParallelization = true)]
    public sealed class AqGreenM58M60SqlMigrationCollection
    {
    }

    [Collection("AQGreen M58-M60 SQL migrations")]
    public sealed class AqGreenM58M60SqlMigrationPostgreSqlTests
    {
        [Fact]
        public async Task ExactSql_ExecutesFromGenuineM57_RecoversAfterInterruptionAndFailedTransaction()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("REPRO_PG"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var adminConnectionString = Environment.GetEnvironmentVariable("REPRO_PG_CONNECTION");
            if (string.IsNullOrWhiteSpace(adminConnectionString))
            {
                throw new InvalidOperationException("REPRO_PG_CONNECTION is required for the M58-M60 PostgreSQL rehearsal.");
            }

            var adminBuilder = new NpgsqlConnectionStringBuilder(adminConnectionString);
            var databaseName = "aqgreen_m58_m60_" + Guid.NewGuid().ToString("N");
            var targetBuilder = new NpgsqlConnectionStringBuilder(adminBuilder.ConnectionString) { Database = databaseName };
            var targetConnectionString = targetBuilder.ConnectionString;
            var created = false;

            try
            {
                await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
                {
                    await admin.OpenAsync();
                    await using var create = admin.CreateCommand();
                    create.CommandText = $"CREATE DATABASE {QuoteIdentifier(databaseName)} TEMPLATE template0 ENCODING 'UTF8'";
                    await create.ExecuteNonQueryAsync();
                    created = true;
                }

                var options = new DbContextOptionsBuilder<AqualLifeStyleDbContext>().UseNpgsql(targetConnectionString).Options;
                var migrations = new string[0];
                await using (var context = new AqualLifeStyleDbContext(options))
                {
                    migrations = context.Database.GetMigrations().ToArray();
                    var m57 = migrations.Single(id => id == "20261125202325_UseLiveEntryParticipationUniqueIndex");
                    await context.GetService<IMigrator>().MigrateAsync(m57);
                }

                var expectedHost = targetBuilder.Host;
                await VerifyIndependentHistoryAsync(targetConnectionString, migrations, 57);

                await using (var context = new AqualLifeStyleDbContext(options))
                {
                    await Assert.ThrowsAsync<SimulatedProcessInterruption>(() => AqGreenM58M60SqlMigration.RunAsync(
                        context,
                        expectedHost,
                        databaseName,
                        id => id == "20261128123707_AddAQGreenAdministratorAdmission"
                            ? throw new SimulatedProcessInterruption()
                            : Task.CompletedTask));
                }

                await VerifyIndependentHistoryAsync(targetConnectionString, migrations, 58);
                await VerifyM59WasNotCommittedAsync(targetConnectionString);
                await InstallCreateIndexFailureAsync(targetConnectionString);

                await using (var context = new AqualLifeStyleDbContext(options))
                {
                    await Assert.ThrowsAsync<PostgresException>(() => AqGreenM58M60SqlMigration.RunAsync(
                        context,
                        expectedHost,
                        databaseName));
                }

                await VerifyIndependentHistoryAsync(targetConnectionString, migrations, 58);
                await VerifyM59WasNotCommittedAsync(targetConnectionString);
                await RemoveCreateIndexFailureAsync(targetConnectionString);

                var previousConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
                var previousExpectedHost = Environment.GetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedHostEnvironmentVariable);
                var previousExpectedDatabase = Environment.GetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedDatabaseEnvironmentVariable);
                try
                {
                    Environment.SetEnvironmentVariable("ConnectionStrings__Default", targetConnectionString);
                    Environment.SetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedHostEnvironmentVariable, expectedHost);
                    Environment.SetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedDatabaseEnvironmentVariable, databaseName);
                    Assert.Equal(0, Program.Main(new[] { AqGreenM58M60SqlMigration.CommandLineArgument }));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("ConnectionStrings__Default", previousConnectionString);
                    Environment.SetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedHostEnvironmentVariable, previousExpectedHost);
                    Environment.SetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedDatabaseEnvironmentVariable, previousExpectedDatabase);
                }

                await VerifyIndependentHistoryAsync(targetConnectionString, migrations, 60);
                await VerifyM60SchemaIndependentlyAsync(targetConnectionString);

                var markerDirectory = Environment.GetEnvironmentVariable("REPRO_MARKER_DIR");
                if (!string.IsNullOrWhiteSpace(markerDirectory))
                {
                    Directory.CreateDirectory(markerDirectory);
                    File.WriteAllText(Path.Combine(markerDirectory, "aqgreen-m58-m60-sql-pg.ran"), "passed");
                }
            }
            finally
            {
                if (created)
                {
                    await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
                    await admin.OpenAsync();
                    await using var terminate = admin.CreateCommand();
                    terminate.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @database AND pid <> pg_backend_pid()";
                    terminate.Parameters.AddWithValue("database", databaseName);
                    await terminate.ExecuteNonQueryAsync();
                    await using var drop = admin.CreateCommand();
                    drop.CommandText = $"DROP DATABASE IF EXISTS {QuoteIdentifier(databaseName)}";
                    await drop.ExecuteNonQueryAsync();
                }
            }
        }

        [Fact]
        public void TargetCheck_RejectsASecondHostOrDatabaseBeforeConnecting()
        {
            var connection = new NpgsqlConnection("Host=primary.example;Database=aqgreen;Username=test;Password=test");
            Assert.Throws<InvalidOperationException>(() => AqGreenM58M60SqlMigration.VerifyExpectedTarget(connection, "other.example", "aqgreen"));
            Assert.Throws<InvalidOperationException>(() => AqGreenM58M60SqlMigration.VerifyExpectedTarget(connection, "primary.example", "other"));
            connection.Dispose();
        }

        private static async Task VerifyIndependentHistoryAsync(string connectionString, string[] migrations, int expectedCount)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"";
            await using var reader = await command.ExecuteReaderAsync();
            var actual = new System.Collections.Generic.List<string>();
            while (await reader.ReadAsync()) actual.Add(reader.GetString(0));
            Assert.Equal(migrations.Take(expectedCount), actual);
        }

        private static async Task VerifyM59WasNotCommittedAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT
  NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'AQGreenHistoricalTreeReviews' AND column_name = 'CancellationEvidenceReference'),
  EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'IX_AQGreenHistoricalTreeReviews_TenantId_ScopeId')";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
        }

        private static async Task InstallCreateIndexFailureAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE OR REPLACE FUNCTION public.aqgreen_m59_test_fail_index() RETURNS event_trigger
LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected M59 transaction failure'; END; $$;
CREATE EVENT TRIGGER aqgreen_m59_test_fail_index ON ddl_command_start WHEN TAG IN ('CREATE INDEX')
EXECUTE FUNCTION public.aqgreen_m59_test_fail_index();";
            await command.ExecuteNonQueryAsync();
        }

        private static async Task RemoveCreateIndexFailureAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP EVENT TRIGGER aqgreen_m59_test_fail_index; DROP FUNCTION public.aqgreen_m59_test_fail_index();";
            await command.ExecuteNonQueryAsync();
        }

        private static async Task VerifyM60SchemaIndependentlyAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
SELECT
  (SELECT count(*) = 5 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'AQGreenHistoricalTreeReviews' AND column_name IN ('ConflictProtectedAt', 'RosterBindingReason', 'RosterBoundAt', 'RosterBoundBy', 'VerifiedMemberCount')),
  EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'CK_AQGHistory_RosterBinding'),
  EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'TR_AQGHistoryReference_OpenOnly' AND tgenabled = 'A')";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.GetBoolean(2));
        }

        private static string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

        private sealed class SimulatedProcessInterruption : Exception
        {
        }
    }
}
