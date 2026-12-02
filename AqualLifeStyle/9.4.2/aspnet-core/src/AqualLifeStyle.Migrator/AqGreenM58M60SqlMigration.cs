using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using AqualLifeStyle.EntityFrameworkCore;

namespace AqualLifeStyle.Migrator
{
    /// <summary>
    /// Narrow, forward-only SQL path for the approved AQGreen M58-M60 set.
    /// This deliberately does not use the general host/tenant migration executor.
    /// </summary>
    public static class AqGreenM58M60SqlMigration
    {
        public const string CommandLineArgument = "--aqgreen-m58-m60-sql";
        public const string ExpectedHostEnvironmentVariable = "AQGREEN_M58_M60_EXPECTED_HOST";
        public const string ExpectedDatabaseEnvironmentVariable = "AQGREEN_M58_M60_EXPECTED_DATABASE";

        private static readonly IReadOnlyList<(string Id, string Sha256)> ApprovedMigrations =
            new List<(string, string)>
            {
                ("20261128123707_AddAQGreenAdministratorAdmission", "bef29e101d3108bf8a788308e645bc4db7ca50c383585e0f6956f894a8b101b6"),
                ("20261128142657_GuardAQGreenHistoricalReviewCancellation", "0808538b2cda1f2b37ecc47e49fa4df806e82471ab503cac491d5805428507e6"),
                ("20261128175927_BindVerifiedAQGreenHistoricalCounts", "52444d7a0960d0a36f54cb7938af244983baeea67f389c9716046cb620b9c371")
            };

        public static async Task RunAsync(
            AqualLifeStyleDbContext context,
            string expectedHost,
            string expectedDatabase,
            Func<string, Task> afterMigrationCommitted = null,
            CancellationToken cancellationToken = default)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            VerifyExpectedTarget(context.Database.GetDbConnection(), expectedHost, expectedDatabase);

            var connection = context.Database.GetDbConnection();
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await VerifyConnectedDatabaseAsync(connection, expectedDatabase, cancellationToken).ConfigureAwait(false);

            var migrations = context.Database.GetMigrations().ToArray();
            var approvedIds = ApprovedMigrations.Select(x => x.Id).ToArray();
            var firstApprovedIndex = Array.IndexOf(migrations, approvedIds[0]);
            if (firstApprovedIndex < 0 ||
                !migrations.Skip(firstApprovedIndex).Take(approvedIds.Length).SequenceEqual(approvedIds) ||
                migrations.Length != firstApprovedIndex + approvedIds.Length)
            {
                throw new InvalidOperationException("The application migration source does not contain exactly the approved M58-M60 tail.");
            }

            var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToArray();
            if (applied.Length < firstApprovedIndex ||
                applied.Length > migrations.Length ||
                !migrations.Take(applied.Length).SequenceEqual(applied))
            {
                throw new InvalidOperationException("The target migration history is not an exact prefix of this application source.");
            }

            if (applied.Length < firstApprovedIndex)
            {
                throw new InvalidOperationException("The target database is earlier than the verified M57 baseline.");
            }

            if (applied.Length == migrations.Length)
            {
                Console.WriteLine("AQGreen M58-M60 already present; no SQL was executed.");
                return;
            }

            var migrator = context.GetService<IMigrator>();
            for (var migrationIndex = applied.Length; migrationIndex < migrations.Length; migrationIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var approvedIndex = migrationIndex - firstApprovedIndex;
                if (approvedIndex < 0 || approvedIndex >= ApprovedMigrations.Count)
                {
                    throw new InvalidOperationException("Refusing to execute a migration outside the approved M58-M60 set.");
                }

                var from = migrationIndex == 0 ? Migration.InitialDatabase : migrations[migrationIndex - 1];
                var to = migrations[migrationIndex];
                var sql = migrator.GenerateScript(from, to, MigrationsSqlGenerationOptions.Script);
                var scriptBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sql)).ToArray();
                var digest = Convert.ToHexString(SHA256.HashData(scriptBytes)).ToLowerInvariant();
                var approved = ApprovedMigrations[approvedIndex];
                if (!string.Equals(to, approved.Id, StringComparison.Ordinal) ||
                    !string.Equals(digest, approved.Sha256, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Pinned SQL verification failed for {approved.Id} (actual sha256 {digest}); no SQL was executed for that migration.");
                }

                if (!ContainsExplicitTransaction(sql))
                {
                    throw new InvalidOperationException($"Pinned SQL for {approved.Id} does not contain an explicit transaction.");
                }

                Console.WriteLine($"Executing approved AQGreen migration {approved.Id} (sha256 {digest}).");
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = sql;
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var after = (await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToArray();
                if (!migrations.Take(migrationIndex + 1).SequenceEqual(after))
                {
                    throw new InvalidOperationException($"Post-migration history readback did not match after {approved.Id}.");
                }

                Console.WriteLine($"Committed and independently read back {approved.Id}.");
                if (afterMigrationCommitted != null)
                {
                    await afterMigrationCommitted(approved.Id).ConfigureAwait(false);
                }
            }
        }

        public static void VerifyExpectedTarget(DbConnection connection, string expectedHost, string expectedDatabase)
        {
            if (connection is not NpgsqlConnection)
            {
                throw new InvalidOperationException("The AQGreen M58-M60 SQL path requires the PostgreSQL provider.");
            }

            if (string.IsNullOrWhiteSpace(expectedHost) || string.IsNullOrWhiteSpace(expectedDatabase))
            {
                throw new InvalidOperationException("An independently verified expected PostgreSQL host and database are required.");
            }

            var target = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            if (string.IsNullOrWhiteSpace(target.Host) || target.Host.Contains(',') ||
                !string.Equals(NormalizeHost(target.Host), NormalizeHost(expectedHost), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(target.Database, expectedDatabase, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The configured PostgreSQL target does not match the independently verified host and database.");
            }
        }

        private static async Task VerifyConnectedDatabaseAsync(
            DbConnection connection,
            string expectedDatabase,
            CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_database(), inet_server_addr()::text, inet_server_port()";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
                !string.Equals(reader.GetString(0), expectedDatabase, StringComparison.Ordinal) ||
                reader.IsDBNull(1) || reader.IsDBNull(2))
            {
                throw new InvalidOperationException("The connected PostgreSQL database identity could not be independently verified.");
            }
        }

        private static bool ContainsExplicitTransaction(string sql)
        {
            var normalized = sql.Replace("\r", string.Empty).ToUpperInvariant();
            return normalized.Contains("START TRANSACTION;", StringComparison.Ordinal) &&
                   normalized.Contains("COMMIT;", StringComparison.Ordinal);
        }

        private static string NormalizeHost(string host) => host.Trim().TrimEnd('.');
    }
}
