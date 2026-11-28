using System;
using System.Threading.Tasks;

namespace AqualLifeStyle.Domain.AQGreen
{
    /// <summary>
    /// Selects prospective invitation joining and validates its resolved destination.
    /// Production requires separately authorized D10 commissioning.
    /// </summary>
    public interface IAQGreenPlacementV2JoiningGate
    {
        Task<bool> IsEnabledAsync(int tenantId);
        Task ValidateDestinationAsync(int tenantId, Guid destinationAreaId);

        // The admin command owns and stabilizes actor, applicant and root authority.
        Task ValidateCompanyAdmissionAsync(int tenantId, int applicantCustomerId, Guid applicantAreaId,
            int rootCustomerId, Guid rootAreaId) =>
            throw new InvalidOperationException("Company joining is not commissioned for this runtime.");
    }
}
