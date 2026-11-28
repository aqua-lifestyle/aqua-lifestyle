using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Abp.Dependency;
using Abp.EntityFrameworkCore;
using AqualLifeStyle.Domain.AQGreen;
using AqualLifeStyle.Domain.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AqualLifeStyle.EntityFrameworkCore
{
    public sealed class AQGreenApprovalAuthorityStabilizer
        : IAQGreenApprovalAuthorityStabilizer, ITransientDependency
    {
        private readonly IDbContextProvider<AqualLifeStyleDbContext> _dbContextProvider;

        public AQGreenApprovalAuthorityStabilizer(
            IDbContextProvider<AqualLifeStyleDbContext> dbContextProvider)
        {
            _dbContextProvider = dbContextProvider;
        }

        public Task<Guid> StabilizeAsync(
            int tenantId,
            int customerId,
            long? areaAdministratorUserId,
            CancellationToken cancellationToken = default) =>
            StabilizeCustomerAsync(tenantId, customerId, areaAdministratorUserId, removed: false, cancellationToken);

        public Task<Guid> StabilizeRemovedCustomerAsync(int tenantId, int customerId,
            long areaAdministratorUserId, CancellationToken cancellationToken = default) =>
            StabilizeCustomerAsync(tenantId, customerId, areaAdministratorUserId, removed: true, cancellationToken);

        private async Task<Guid> StabilizeCustomerAsync(int tenantId, int customerId,
            long? areaAdministratorUserId, bool removed, CancellationToken cancellationToken)
        {
            if (tenantId <= 0) throw new ArgumentOutOfRangeException(nameof(tenantId));
            if (customerId <= 0) throw new ArgumentOutOfRangeException(nameof(customerId));
            if (areaAdministratorUserId <= 0)
                throw new ArgumentOutOfRangeException(nameof(areaAdministratorUserId));

            var context = GetReadCommittedPostgreSqlContext();
            var customer = await LockCustomerRowAsync(context, tenantId, customerId, cancellationToken);
            if (customer == null || customer.IsDeleted != removed || !customer.AreaId.HasValue)
                throw new AQGreenPlacementConflictException(
                    "AQGreen approval requires a current participant Area assignment.");

            var areaId = customer.AreaId.Value;
            var area = await context.Areas
                .FromSqlInterpolated(
                    $"SELECT * FROM public.\"Areas\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = {areaId} FOR UPDATE")
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(cancellationToken);
            if (area == null || area.IsDeleted || !area.IsActive)
                throw new AQGreenPlacementConflictException(
                    "AQGreen approval requires an active participant Area.");

            if (areaAdministratorUserId.HasValue)
            {
                _ = await context.AreaAdminAssignments
                    .FromSqlInterpolated(
                        $"SELECT * FROM public.\"AreaAdminAssignments\" WHERE \"TenantId\" = {tenantId} AND \"AreaId\" = {areaId} AND \"UserId\" = {areaAdministratorUserId.Value} AND \"RevokedAt\" IS NULL AND NOT \"IsDeleted\" FOR UPDATE")
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .SingleOrDefaultAsync(cancellationToken);
                // A missing row means the later authoritative authorization check
                // denies the command. Existing grant/revocation rows are locked so
                // authority that was present cannot disappear before commit.
            }

            return areaId;
        }

        public async Task LockCustomerAsync(int tenantId, int customerId, CancellationToken cancellationToken = default)
        {
            if (tenantId <= 0) throw new ArgumentOutOfRangeException(nameof(tenantId));
            if (customerId <= 0) throw new ArgumentOutOfRangeException(nameof(customerId));
            if (await LockCustomerRowAsync(GetReadCommittedPostgreSqlContext(), tenantId, customerId, cancellationToken) == null)
                throw new AQGreenPlacementConflictException("The customer no longer exists.");
        }

        public async Task<bool> TryLockCompanyCheckoutRootAsync(int tenantId, int customerId, Guid participantId, Guid areaId)
        {
            var context = _dbContextProvider.GetDbContext();
            if (!context.Database.IsNpgsql() || context.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
                throw new InvalidOperationException("Company checkout root stabilization requires a Serializable PostgreSQL transaction.");

            using var command = (NpgsqlCommand)context.Database.GetDbConnection().CreateCommand();
            command.Transaction = (NpgsqlTransaction)context.Database.CurrentTransaction.GetDbTransaction();
            command.CommandText = """
                    SELECT 1 FROM public."Customers" c
                    JOIN public."EntryParticipations" p ON p."TenantId" = c."TenantId" AND p."CustomerId" = c."Id"
                    JOIN public."Areas" a ON a."TenantId" = c."TenantId" AND a."Id" = c."AreaId"
                    WHERE c."TenantId" = @tenant AND c."Id" = @customer AND p."Id" = @participant AND a."Id" = @area
                    FOR SHARE OF c, p, a
                    """;
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("participant", participantId);
            command.Parameters.AddWithValue("area", areaId);
            try
            {
                // Administrative edits take a row update lock on Customers.
                // PostgreSQL rejects a locking read of a changed row under
                // Serializable isolation. Use the caller's transaction directly
                // so the SQLSTATE is not wrapped by EF's execution strategy.
                return (await command.ExecuteScalarAsync()) is 1;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure)
            {
                // The caller denies checkout and disposes the aborted transaction.
                return false;
            }
        }

        private static Task<Customer> LockCustomerRowAsync(AqualLifeStyleDbContext context,
            int tenantId, int customerId, CancellationToken cancellationToken) => context.Customers
            .FromSqlInterpolated(
                $"SELECT * FROM public.\"Customers\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = {customerId} FOR UPDATE")
            .IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(cancellationToken);

        private AqualLifeStyleDbContext GetReadCommittedPostgreSqlContext()
        {
            var context = _dbContextProvider.GetDbContext();
            if (!context.Database.IsNpgsql())
                throw new NotSupportedException(
                    "AQGreen V2 approval authority stabilization requires PostgreSQL.");
            if (context.Database.CurrentTransaction == null)
                throw new InvalidOperationException(
                    "AQGreen V2 approval requires a caller-owned database transaction.");
            if (context.Database.CurrentTransaction.GetDbTransaction().IsolationLevel !=
                IsolationLevel.ReadCommitted)
                throw new InvalidOperationException(
                    "AQGreen V2 approval requires a READ COMMITTED transaction.");
            return context;
        }
    }

}
