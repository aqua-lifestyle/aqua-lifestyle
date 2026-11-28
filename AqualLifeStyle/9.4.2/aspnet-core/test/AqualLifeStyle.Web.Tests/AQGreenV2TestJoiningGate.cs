using System;
using System.Threading;
using System.Threading.Tasks;
using Abp.Dependency;
using AqualLifeStyle.Domain.AQGreen;

namespace AqualLifeStyle.Web.Tests
{
    public sealed class AQGreenV2TestJoiningGate
        : IAQGreenPlacementV2JoiningGate, ISingletonDependency
    {
        private readonly AsyncLocal<int?> _tenant = new();
        public Task<bool> IsEnabledAsync(int tenantId) =>
            Task.FromResult(_tenant.Value == tenantId);
        public Task ValidateDestinationAsync(int tenantId, Guid destinationAreaId) => Task.CompletedTask;
        public Task ValidateCompanyAdmissionAsync(int tenantId, int applicantCustomerId, Guid applicantAreaId,
            int rootCustomerId, Guid rootAreaId) => _tenant.Value == tenantId ? Task.CompletedTask :
                throw new InvalidOperationException("The synthetic tenant gate is disabled.");
        public IDisposable Enable(int tenantId)
        {
            var previous = _tenant.Value;
            _tenant.Value = tenantId;
            return new ResetScope(() => _tenant.Value = previous);
        }
    }
}
