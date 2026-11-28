using System;
using System.Linq;
using System.Threading.Tasks;
using Abp.Dependency;
using Abp.Domain.Repositories;
using AqualLifeStyle.Domain.AQGreen;
using AqualLifeStyle.Domain.Customers;
using AqualLifeStyle.Domain.Onyx;
using Microsoft.EntityFrameworkCore;

namespace AqualLifeStyle.Application.ProgrammeParticipations
{
    public sealed record AQGreenCompanyRoot(Customer Customer, Guid ParticipantId);

    public sealed class AQGreenCompanyRootResolver(
        IRepository<AQGreenNetworkPlacement, Guid> placements,
        IRepository<EntryParticipation, Guid> participations,
        ICustomerRepository customers) : ITransientDependency
    {
        public Task<AQGreenCompanyRoot> FindEligibleRootAsync(int tenantId, Guid scopeId) =>
            (from placement in placements.GetAll().AsNoTracking()
             join entry in participations.GetAll().AsNoTracking() on placement.ParticipantId equals entry.Id
             join customer in customers.GetAll().AsNoTracking() on entry.CustomerId equals customer.Id
             where placement.TenantId == tenantId && entry.TenantId == tenantId && customer.TenantId == tenantId &&
                   placement.PlacementTreeScopeId == scopeId && !placement.PlacementParentParticipantId.HasValue &&
                   entry.Status == EntryParticipationStatus.Active && customer.IsActive
             select new AQGreenCompanyRoot(customer, entry.Id)).SingleOrDefaultAsync();
    }
}
