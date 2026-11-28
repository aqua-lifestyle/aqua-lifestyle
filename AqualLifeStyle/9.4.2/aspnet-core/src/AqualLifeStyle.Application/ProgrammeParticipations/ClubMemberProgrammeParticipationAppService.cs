using System;
using System.Linq;
using System.Threading.Tasks;
using System.Transactions;
using Abp.Auditing;
using Abp.Authorization;
using Abp.Domain.Repositories;
using Abp.Domain.Uow;
using Abp.Runtime.Session;
using Abp.UI;
using AqualLifeStyle.Application.ProgrammeParticipations.Dto;
using AqualLifeStyle.Application.Recruitment;
using AqualLifeStyle.Authorization;
using AqualLifeStyle.Domain.AQGreen;
using AqualLifeStyle.Domain.Customers;
using AqualLifeStyle.Domain.Enums;
using AqualLifeStyle.Domain.Memberships;
using AqualLifeStyle.Domain.Onyx;
using AqualLifeStyle.Domain.Payments;
using AqualLifeStyle.Payments.Yoco;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AqualLifeStyle.Application.ProgrammeParticipations
{
    [AbpAuthorize]
    [Audited]
    public class ClubMemberProgrammeParticipationAppService
        : AqualLifeStyleAppServiceBase, IClubMemberProgrammeParticipationAppService
    {
        private readonly ICustomerRepository _customerRepository;
        private readonly IRepository<CustomerAreaAssignment, Guid>
            _customerAreaAssignmentRepository;
        private readonly IMembershipRepository _membershipRepository;
        private readonly IRepository<EntryParticipation, Guid> _entryParticipationRepository;
        private readonly IRepository<AQGreenIndependentRootRequest, Guid> _independentRootRequests;
        private readonly IAQGreenReconciliationEvidenceSnapshot _sourceSnapshot;
        private readonly IRepository<OnyxParticipation, Guid> _onyxParticipationRepository;
        private readonly IRepository<DirectOnyxCheckoutIntent, Guid>
            _directOnyxCheckoutIntentRepository;
        private readonly IRepository<AQGreenJoiningCheckout, Guid>
            _aqGreenJoiningCheckoutRepository;
        private readonly IRepository<OnyxTravelBenefitEntitlement, Guid>
            _travelBenefitRepository;
        private readonly IRepository<AQGreenFuneralCoverEntitlement, Guid>
            _funeralCoverRepository;
        private readonly ICurrentProgrammeTermsProvider _termsProvider;
        private readonly IProgrammeInvitationResolver _invitationResolver;
        private readonly IAQGreenPlacementV2JoiningGate _v2JoiningGate;
        private readonly AQGreenInvitationAttributionRecorder _attributionRecorder;
        private readonly IYocoCheckoutGateway _yocoCheckoutGateway;
        private readonly IUnitOfWorkManager _unitOfWorkManager;
        private readonly IHostedPaymentCheckoutLock _hostedPaymentCheckoutLock;
        private readonly IConfiguration _configuration;

        protected virtual DateTime UtcNow => DateTime.UtcNow;

        public IAQGreenProspectiveJoiningRecorder ProspectiveJoiningRecorder { get; set; }
        public IRepository<AQGreenRecruitmentAttribution, Guid> RecruitmentAttributions { get; set; }
        public IRepository<AQGreenRecruitmentAttributionConfirmation, Guid> AttributionConfirmations { get; set; }
        public AQGreenCompanyRootResolver CompanyRootResolver { get; set; }
        public IAQGreenApprovalAuthorityStabilizer ApprovalAuthorityStabilizer { get; set; }

        public ClubMemberProgrammeParticipationAppService(
            ICustomerRepository customerRepository,
            IRepository<CustomerAreaAssignment, Guid> customerAreaAssignmentRepository,
            IMembershipRepository membershipRepository,
            IRepository<EntryParticipation, Guid> entryParticipationRepository,
            IRepository<AQGreenIndependentRootRequest, Guid> independentRootRequests,
            IAQGreenReconciliationEvidenceSnapshot sourceSnapshot,
            IRepository<OnyxParticipation, Guid> onyxParticipationRepository,
            IRepository<DirectOnyxCheckoutIntent, Guid> directOnyxCheckoutIntentRepository,
            IRepository<AQGreenJoiningCheckout, Guid> aqGreenJoiningCheckoutRepository,
            IRepository<OnyxTravelBenefitEntitlement, Guid> travelBenefitRepository,
            IRepository<AQGreenFuneralCoverEntitlement, Guid> funeralCoverRepository,
            ICurrentProgrammeTermsProvider termsProvider,
            IProgrammeInvitationResolver invitationResolver,
            IYocoCheckoutGateway yocoCheckoutGateway,
            IHostedPaymentCheckoutLock hostedPaymentCheckoutLock,
            IUnitOfWorkManager unitOfWorkManager,
            IConfiguration configuration,
            IAQGreenPlacementV2JoiningGate v2JoiningGate,
            AQGreenInvitationAttributionRecorder attributionRecorder)
        {
            _customerRepository = customerRepository;
            _customerAreaAssignmentRepository = customerAreaAssignmentRepository;
            _membershipRepository = membershipRepository;
            _entryParticipationRepository = entryParticipationRepository;
            _independentRootRequests = independentRootRequests;
            _sourceSnapshot = sourceSnapshot;
            _onyxParticipationRepository = onyxParticipationRepository;
            _directOnyxCheckoutIntentRepository = directOnyxCheckoutIntentRepository;
            _aqGreenJoiningCheckoutRepository = aqGreenJoiningCheckoutRepository;
            _travelBenefitRepository = travelBenefitRepository;
            _funeralCoverRepository = funeralCoverRepository;
            _termsProvider = termsProvider;
            _invitationResolver = invitationResolver;
            _v2JoiningGate = v2JoiningGate;
            _attributionRecorder = attributionRecorder;
            _yocoCheckoutGateway = yocoCheckoutGateway;
            _hostedPaymentCheckoutLock = hostedPaymentCheckoutLock;
            _unitOfWorkManager = unitOfWorkManager;
            _configuration = configuration;
        }

        [AbpAuthorize(AquaPermissions.ProgrammeParticipations.ViewSelf)]
        [UnitOfWork]
        public async Task<MyProgrammeParticipationsDto> GetMyParticipationsAsync()
        {
            var customer = await GetCurrentActiveCustomerAsync();
            var entry = await _entryParticipationRepository.GetAll()
                .Include(participation => participation.ApprovalDecisions)
                .FirstOrDefaultAsync(participation => participation.CustomerId == customer.Id);
            var onyx = await _onyxParticipationRepository.GetAll()
                .Include(participation => participation.ApprovalDecisions)
                .FirstOrDefaultAsync(participation => participation.CustomerId == customer.Id);
            var directOnyxCheckout = await _directOnyxCheckoutIntentRepository.FirstOrDefaultAsync(
                intent =>
                    intent.CustomerId == customer.Id &&
                    (intent.Status == HostedPaymentCheckoutStatus.PreparingCheckout ||
                     intent.Status == HostedPaymentCheckoutStatus.AwaitingPayment));
            AQGreenJoiningCheckout aqGreenCheckout = null;
            if (entry != null)
            {
                aqGreenCheckout = await _aqGreenJoiningCheckoutRepository.GetAll()
                    .Where(checkout =>
                        checkout.ParticipationId == entry.Id &&
                        (checkout.Status == HostedPaymentCheckoutStatus.PreparingCheckout ||
                         checkout.Status == HostedPaymentCheckoutStatus.AwaitingPayment))
                    .OrderByDescending(checkout => checkout.CreatedAt)
                    .FirstOrDefaultAsync();
            }
            var travelBenefit =
                await _travelBenefitRepository.FirstOrDefaultAsync(
                    entitlement => entitlement.CustomerId == customer.Id);
            var funeralCover =
                await _funeralCoverRepository.FirstOrDefaultAsync(
                    entitlement => entitlement.CustomerId == customer.Id);

            var entryDto = entry == null ? null : Map(entry, await GetClubMemberNumberAsync(entry.RecruiterCustomerId));
            if (entryDto != null && await FindCompanyRegistrationAsync(entry) is { } company)
            {
                entryDto.CompanyRegistered = true;
                entryDto.JoinedIndependently = false;
                entryDto.RequiresCompanyAcceptance = !await AttributionConfirmations.GetAll().AnyAsync(c =>
                    c.TenantId == entry.TenantId && c.AttributionId == company.Id && c.ConfirmedByUserId == customer.UserId &&
                    c.ConfirmationMethod == AQGreenAttributionConfirmationMethod.CompanyAdmissionAcceptance &&
                    c.EvidenceReferenceId == company.SourceReferenceId);
            }
            return new MyProgrammeParticipationsDto
            {
                ClubMemberNumber = customer.ClubMemberNumber,
                AreaId = customer.AreaId,
                AreaName = customer.Area?.Name,
                Entry = entryDto,
                Onyx = onyx == null
                    ? null
                    : Map(onyx, await GetClubMemberNumberAsync(onyx.RecruiterCustomerId)),
                PendingAQGreenCheckout = MapPendingCheckout(aqGreenCheckout),
                PendingDirectOnyxCheckout = directOnyxCheckout == null ||
                    string.IsNullOrWhiteSpace(directOnyxCheckout.CheckoutUrl)
                    ? null
                    : new PendingProgrammeCheckoutDto
                    {
                        Amount = directOnyxCheckout.Amount,
                        Currency = directOnyxCheckout.Currency,
                        CheckoutUrl = directOnyxCheckout.CheckoutUrl,
                        Status = "Awaiting payment"
                    },
                FuneralCover = funeralCover == null
                    ? null
                    : new AQGreenFuneralCoverDto
                    {
                        Status = "Included",
                        CoverAmount = funeralCover.FuneralCoverAmount,
                        Currency = funeralCover.Currency,
                        IncludedAt = funeralCover.IncludedAt
                    },
                TravelBenefit = travelBenefit == null
                    ? null
                    : Map(travelBenefit)
            };
        }

        private static PendingProgrammeCheckoutDto MapPendingCheckout(
            HostedPaymentCheckout checkout) =>
            checkout == null || string.IsNullOrWhiteSpace(checkout.CheckoutUrl)
                ? null
                : new PendingProgrammeCheckoutDto
                {
                    CheckoutId = checkout.Id,
                    Amount = checkout.Amount,
                    Currency = checkout.Currency,
                    CheckoutUrl = checkout.CheckoutUrl,
                    Status = "Awaiting payment",
                    JoiningSchedule = checkout is AQGreenJoiningCheckout aqGreen
                        ? aqGreen.Schedule
                        : null,
                    JoiningStage = checkout is AQGreenJoiningCheckout joining
                        ? joining.Stage
                        : null
                };

        private static OnyxTravelBenefitDto Map(
            OnyxTravelBenefitEntitlement entitlement) =>
            new OnyxTravelBenefitDto
            {
                Status = entitlement.Status == OnyxTravelBenefitStatus.Active
                    ? "Available"
                    : "Waiting period",
                EligibleAt = entitlement.EligibleAt,
                WaitingPeriodEndsAt = entitlement.WaitingPeriodEndsAt,
                ActivatedAt = entitlement.ActivatedAt,
                MemberTripContributionPercent =
                    entitlement.MemberTripContributionPercent
            };

        [AbpAuthorize(AquaPermissions.ProgrammeParticipations.Join)]
        [UnitOfWork(true)]
        public async Task<ProgrammeParticipationDto> StartEntryAsync(
            StartEntryParticipationInput input)
        {
            input ??= new StartEntryParticipationInput();
            var customerId = await GetCurrentActiveCustomerIdAsync();
            var tenantId = GetRequiredTenantId("Programme participation is unavailable.");
            var useV2Joining = await _v2JoiningGate.IsEnabledAsync(tenantId);
            if (useV2Joining && CurrentUnitOfWork?.Options.IsTransactional != true)
                throw new InvalidOperationException(
                    "AQGreen V2 invitation acceptance requires a transactional unit of work.");
            if (useV2Joining && (input.RecruiterCustomerId.HasValue ||
                                 string.IsNullOrWhiteSpace(input.InviteCode) != input.RequestIndependentRoot))
                throw new UserFriendlyException(
                    "Choose an AQGreen invitation or explicitly request an independent network.",
                    "Missing or conflicting invitations cannot create a network root.");
            if (useV2Joining && input.RequestIndependentRoot &&
                !await _sourceSnapshot.HasIndependentRootStorageAsync())
                throw new UserFriendlyException("Independent AQGreen network requests are not available during the schema transition.");
            if (PilotMode.IsEnabled)
            {
                if (input.RecruiterCustomerId.HasValue || string.IsNullOrWhiteSpace(input.InviteCode))
                    throw new UserFriendlyException("The pilot requires a sponsor invitation. Root admission is a separate privileged action.");
                var prior = await _entryParticipationRepository.FirstOrDefaultAsync(item => item.CustomerId == customerId);
                if (prior != null)
                {
                    if (ProspectiveJoiningRecorder == null) throw new InvalidOperationException("The V2 joining recorder is unavailable.");
                    await ProspectiveJoiningRecorder.ValidateReplayAsync(prior, input.InviteCode);
                    return Map(prior, await GetClubMemberNumberAsync(prior.RecruiterCustomerId));
                }
            }
            var requestedPlacement = await ResolveRequestedRecruiterAsync(
                input.RecruiterCustomerId,
                input.InviteCode,
                RecruitmentProgrammeKeys.AQGreen,
                customerId,
                tenantId);
            var customer = await GetCurrentActiveCustomerAsync();
            var recruiterCustomerId = requestedPlacement.RecruiterCustomerId;
            if (useV2Joining)
            {
                if (!input.RequestIndependentRoot)
                    await _v2JoiningGate.ValidateDestinationAsync(tenantId,
                        requestedPlacement.InvitationPlacement.RecruiterArea.Id);
                await EnsureNoLegacyAQGreenMembershipAsync(customer);
            }
            await ClearLegacyProgrammeMembershipAssignmentAsync(
                customer,
                MembershipType.AQGreen,
                "AQGreen");
            var existing = await _entryParticipationRepository.FirstOrDefaultAsync(
                participation => participation.CustomerId == customer.Id);
            if (existing != null)
            {
                EnsureSameRecruiter(existing.RecruiterCustomerId, recruiterCustomerId, "AQGreen");
                if (useV2Joining)
                {
                    if (input.RequestIndependentRoot)
                    {
                        var request = await _independentRootRequests.GetAll().AsNoTracking().SingleOrDefaultAsync(r =>
                            r.TenantId == tenantId && r.ParticipantId == existing.Id);
                        if (request?.RequestedByUserId != AbpSession.GetUserId() || request.RequestedAt < existing.StartedAt)
                            throw new InvalidOperationException("The independent network request is absent or conflicts with joining.");
                    }
                    else await _attributionRecorder.RecordAsync(existing,
                        requestedPlacement.InvitationPlacement, AbpSession.GetUserId(), UtcNow, isNew: false);
                }
                if (PilotMode.IsEnabled)
                    await ProspectiveJoiningRecorder.ValidateReplayAsync(existing, input.InviteCode);
                return Map(existing, await GetClubMemberNumberAsync(existing.RecruiterCustomerId));
            }

            EntryParticipation participation;
            if (recruiterCustomerId.HasValue)
            {
                var recruiter = await GetActiveEntryRecruiterAsync(
                    customer.TenantId.Value,
                    customer.Id,
                    recruiterCustomerId.Value);
                if (requestedPlacement.InvitationPlacement != null)
                {
                    var previousAreaId = customer.AreaId;
                    customer.MoveToArea(
                        requestedPlacement.InvitationPlacement.RecruiterArea,
                        UtcNow,
                        "AQGreen invitation placement");
                    if (customer.AreaId != previousAreaId)
                    {
                        await _customerAreaAssignmentRepository.InsertAsync(
                            customer.AreaAssignments.Single(assignment =>
                                assignment.IsCurrent));
                    }
                }
                participation = EntryParticipation.StartUnderRecruiter(
                    customer.TenantId.Value,
                    customer.Id,
                    recruiter,
                    _termsProvider.GetEntryTerms(),
                    UtcNow);
            }
            else
            {
                participation = EntryParticipation.StartIndependently(
                    customer.TenantId.Value,
                    customer.Id,
                    _termsProvider.GetEntryTerms(),
                    UtcNow);
            }

            await _entryParticipationRepository.InsertAsync(participation);
            if (useV2Joining)
            {
                if (input.RequestIndependentRoot)
                    await _independentRootRequests.InsertAsync(AQGreenIndependentRootRequest.Record(
                        tenantId, participation.Id, AbpSession.GetUserId(), UtcNow));
                else await _attributionRecorder.RecordAsync(participation,
                    requestedPlacement.InvitationPlacement, AbpSession.GetUserId(), UtcNow, isNew: true);
            }
            await CurrentUnitOfWork.SaveChangesAsync();
            if (PilotMode.IsEnabled)
            {
                if (ProspectiveJoiningRecorder == null) throw new InvalidOperationException("The V2 joining recorder is unavailable.");
                await ProspectiveJoiningRecorder.RecordAsync(participation,
                    requestedPlacement.InvitationPlacement, AbpSession.GetUserId(), UtcNow);
                await CurrentUnitOfWork.SaveChangesAsync();
            }
            Logger.Info(
                $"AQGreen participation started tenant={customer.TenantId} customer={customer.Id} independent={participation.JoinedIndependently}");
            return Map(participation, await GetClubMemberNumberAsync(participation.RecruiterCustomerId));
        }

        [AbpAuthorize(AquaPermissions.ProgrammeParticipations.Join)]
        [UnitOfWork(IsDisabled = true)]
        public async Task<ProgrammeCheckoutDto> CreateAQGreenJoiningCheckoutAsync(
            CreateAQGreenJoiningCheckoutInput input)
        {
            if (input?.Schedule == null)
                throw new UserFriendlyException(
                    "Select an AQGreen joining payment schedule.");
            var tenantId = GetRequiredTenantId("AQGreen payment is unavailable.");
            AQGreenJoiningCheckout paymentCheckout;
            var ownsCheckoutPreparation = false;

            using (var uow = _unitOfWorkManager.Begin(new UnitOfWorkOptions
            {
                IsTransactional = true,
                IsolationLevel = IsolationLevel.Serializable
            }))
            using (_unitOfWorkManager.Current.SetTenantId(tenantId))
            {
                var customerId = await GetCurrentActiveCustomerIdAsync();
                // Use the immutable attribution and placement as lock hints. Acquire
                // both customer transition locks together, in their existing order.
                var participation = await _entryParticipationRepository.FirstOrDefaultAsync(
                    candidate => candidate.CustomerId == customerId && candidate.TenantId == tenantId);
                var company = participation == null ? null : await FindCompanyRegistrationAsync(participation);
                var root = company == null ? null : await CompanyRootResolver.FindEligibleRootAsync(tenantId, company.SourceReferenceId);
                if (company != null && (root == null || !root.Customer.AreaId.HasValue))
                    throw CompanyCheckoutDestinationUnavailable();
                await _hostedPaymentCheckoutLock.AcquireCustomerAreaTransitionsAsync(root == null
                    ? new[] { customerId } : new[] { customerId, root.Customer.Id });
                var customer = await GetCurrentActiveCustomerAsync();
                var v2Joining = await _v2JoiningGate.IsEnabledAsync(tenantId);
                if (v2Joining)
                    await EnsureNoLegacyAQGreenMembershipAsync(customer);
                if (participation == null)
                    throw new UserFriendlyException(
                        "Join AQGreen before starting payment.",
                        "Your network placement must be recorded before checkout.");
                if (participation.Status == EntryParticipationStatus.Active)
                    throw new UserFriendlyException(
                        "Your AQGreen participation is already active.",
                        "No additional joining payment is required.");
                if (participation.JoiningPaymentAmount <= 0m ||
                    (!participation.JoiningPaymentSchedule.HasValue &&
                     (participation.RegistrationPaymentId.HasValue ||
                      participation.ActivationPaymentId.HasValue)))
                    throw new UserFriendlyException(
                        "Online payment is unavailable for this historical AQGreen record.",
                        "Contact the club team so an existing payment is not charged again.");

                await _hostedPaymentCheckoutLock.AcquireAQGreenParticipationAsync(
                    participation.Id);
                if (company != null)
                {
                    if (!v2Joining || !customer.AreaId.HasValue)
                        throw new UserFriendlyException("Company registration requires an authorized AQGreen Area and V2 joining.");
                    if (!await ApprovalAuthorityStabilizer.TryLockCompanyCheckoutRootAsync(tenantId,
                        root.Customer.Id, root.ParticipantId, root.Customer.AreaId.Value))
                        throw CompanyCheckoutDestinationUnavailable();
                    await ValidateCompanyCheckoutDestinationAsync(tenantId, customer.Id, customer.AreaId.Value, company.SourceReferenceId, root);
                    var consent = await AttributionConfirmations.FirstOrDefaultAsync(c => c.TenantId == tenantId && c.AttributionId == company.Id);
                    if (consent == null)
                    {
                        if (!input.AcceptCompanyRegistration)
                            throw new UserFriendlyException("Accept your company registration before starting payment.");
                        await AttributionConfirmations.InsertAsync(AQGreenRecruitmentAttributionConfirmation.Confirm(company,
                            UtcNow, customer.UserId, AQGreenAttributionConfirmationMethod.CompanyAdmissionAcceptance,
                            company.SourceReferenceId, AQGreenRecruitmentAttributionRules.CurrentVersion));
                    }
                    else if (consent.ConfirmedByUserId != customer.UserId ||
                        consent.ConfirmationMethod != AQGreenAttributionConfirmationMethod.CompanyAdmissionAcceptance ||
                        consent.EvidenceReferenceId != company.SourceReferenceId)
                        throw new UserFriendlyException("The registration acceptance requires reconciliation.");
                }

                var activeCheckouts = await _aqGreenJoiningCheckoutRepository.GetAll()
                    .Where(checkout =>
                        checkout.ParticipationId == participation.Id &&
                        (checkout.Status == HostedPaymentCheckoutStatus.PreparingCheckout ||
                         checkout.Status == HostedPaymentCheckoutStatus.AwaitingPayment))
                    .ToListAsync();
                if (activeCheckouts.Count > 1)
                    throw new InvalidOperationException(
                        "More than one active AQGreen joining checkout exists.");

                participation.SelectJoiningPaymentSchedule(input.Schedule.Value);
                var stage = participation.GetNextJoiningPaymentStage();
                var amount = participation.GetNextJoiningPaymentAmount();
                paymentCheckout = activeCheckouts.SingleOrDefault();
                if (paymentCheckout != null &&
                    (paymentCheckout.Schedule != input.Schedule.Value ||
                     paymentCheckout.Stage != stage))
                    throw new UserFriendlyException(
                        "Another AQGreen payment checkout is still active.",
                        "A competing checkout requires authoritative terminal evidence before another schedule can be selected.");
                if (paymentCheckout == null)
                {
                    paymentCheckout = AQGreenJoiningCheckout.Create(
                        tenantId,
                        participation.Id,
                        customer.Id,
                        input.Schedule.Value,
                        stage,
                        amount,
                        participation.Currency,
                        UtcNow);
                    await _aqGreenJoiningCheckoutRepository.InsertAsync(paymentCheckout);
                    await _unitOfWorkManager.Current.SaveChangesAsync();
                    ownsCheckoutPreparation = true;
                }

                await uow.CompleteAsync();
            }

            if (!string.IsNullOrWhiteSpace(paymentCheckout.CheckoutUrl))
                return MapCheckout(paymentCheckout);
            if (!ownsCheckoutPreparation)
                throw new UserFriendlyException(
                    "Your AQGreen payment checkout is still being prepared.",
                    "Try again shortly. Contact the club team if it remains unavailable; do not start a competing payment.");

            var checkout = await CreateYocoCheckoutAsync(
                paymentCheckout,
                YocoCheckoutMetadata.AQGreenJoiningCheckoutId,
                YocoCheckoutMetadata.AQGreenJoiningPurpose,
                "AQGreen joining payment",
                "aqgreen");

            using (var uow = _unitOfWorkManager.Begin(new UnitOfWorkOptions
            {
                IsTransactional = true
            }))
            using (_unitOfWorkManager.Current.SetTenantId(tenantId))
            {
                await _hostedPaymentCheckoutLock.AcquireCheckoutAsync(paymentCheckout.Id);
                paymentCheckout = await _aqGreenJoiningCheckoutRepository.GetAsync(paymentCheckout.Id);
                paymentCheckout.RecordCheckout(checkout.Id, checkout.RedirectUrl, UtcNow);
                await _unitOfWorkManager.Current.SaveChangesAsync();
                await uow.CompleteAsync();
            }

            Logger.Info(
                $"AQGreen joining checkout created tenant={tenantId} checkout={paymentCheckout.Id}");
            return MapCheckout(paymentCheckout);
        }

        [AbpAuthorize(AquaPermissions.ProgrammeParticipations.Join)]
        [UnitOfWork(IsDisabled = true)]
        public async Task<ProgrammeCheckoutDto> CreateDirectOnyxCheckoutAsync(
            CreateDirectOnyxCheckoutInput input)
        {
            PilotMode.DenyOutsidePilot("Direct Onyx checkout");
            input ??= new CreateDirectOnyxCheckoutInput();
            var tenantId = GetRequiredTenantId("Onyx checkout is unavailable.");
            DirectOnyxCheckoutIntent intent;
            var ownsCheckoutPreparation = false;

            using (var uow = _unitOfWorkManager.Begin(new UnitOfWorkOptions
            {
                IsTransactional = true,
                IsolationLevel = IsolationLevel.Serializable
            }))
            using (_unitOfWorkManager.Current.SetTenantId(tenantId))
            {
                var customer = await GetCurrentActiveCustomerAsync();
                await _hostedPaymentCheckoutLock.AcquireDirectOnyxCustomerAsync(
                    customer.Id);
                var requestedPlacement = await ResolveRequestedRecruiterAsync(
                    input.RecruiterCustomerId,
                    input.InviteCode,
                    RecruitmentProgrammeKeys.Onyx,
                    customer.Id,
                    customer.TenantId.Value);
                var recruiterCustomerId = requestedPlacement.RecruiterCustomerId;
                if (recruiterCustomerId.HasValue)
                {
                    await GetActiveOnyxRecruiterAsync(
                        customer.TenantId.Value,
                        customer.Id,
                        recruiterCustomerId.Value);
                }

                var existingParticipation = await _onyxParticipationRepository.FirstOrDefaultAsync(
                    participation => participation.CustomerId == customer.Id);
                if (existingParticipation != null)
                    throw new UserFriendlyException(
                        "You already participate in Onyx.",
                        "No additional Onyx payment is required through this joining flow.");

                intent = await _directOnyxCheckoutIntentRepository.FirstOrDefaultAsync(
                    checkout => checkout.CustomerId == customer.Id &&
                                (checkout.Status == HostedPaymentCheckoutStatus.PreparingCheckout ||
                                 checkout.Status == HostedPaymentCheckoutStatus.AwaitingPayment));
                if (intent == null)
                {
                    var membership = await GetCurrentOnyxMembershipAsync(customer.TenantId.Value);
                    intent = DirectOnyxCheckoutIntent.Create(
                        customer.TenantId.Value,
                        customer.Id,
                        recruiterCustomerId,
                        input.InviteCode,
                        membership.Id,
                        _termsProvider.GetDirectOnyxTerms(),
                        UtcNow);
                    await _directOnyxCheckoutIntentRepository.InsertAsync(intent);
                    await _unitOfWorkManager.Current.SaveChangesAsync();
                    ownsCheckoutPreparation = true;
                }
                else
                {
                    EnsureSameCheckoutPlacement(intent, recruiterCustomerId, input.InviteCode);
                }

                await uow.CompleteAsync();
            }

            if (!string.IsNullOrWhiteSpace(intent.CheckoutUrl))
                return MapCheckout(intent);
            if (!ownsCheckoutPreparation)
                throw new UserFriendlyException(
                    "Your Onyx payment checkout is still being prepared.",
                    "Try again shortly. Contact the club team if it remains unavailable; do not start another payment.");

            var checkout = await CreateYocoCheckoutAsync(
                intent,
                YocoCheckoutMetadata.DirectOnyxCheckoutIntentId,
                YocoCheckoutMetadata.DirectOnyxPurpose,
                "Direct Onyx participation",
                "onyx");

            using (var uow = _unitOfWorkManager.Begin(new UnitOfWorkOptions
            {
                IsTransactional = true
            }))
            using (_unitOfWorkManager.Current.SetTenantId(tenantId))
            {
                await _hostedPaymentCheckoutLock.AcquireCheckoutAsync(intent.Id);
                intent = await _directOnyxCheckoutIntentRepository.GetAsync(intent.Id);
                intent.RecordCheckout(checkout.Id, checkout.RedirectUrl, UtcNow);
                await _unitOfWorkManager.Current.SaveChangesAsync();
                await uow.CompleteAsync();
            }

            Logger.Info(
                $"Direct Onyx checkout created tenant={tenantId} intent={intent.Id} independent={!intent.RecruiterCustomerId.HasValue}");
            return MapCheckout(intent);
        }

        private Uri GetClientRootAddress(bool allowIsolatedLoopback)
        {
            var configured = _configuration["App:ClientRootAddress"];
            var environment = _configuration["ASPNETCORE_ENVIRONMENT"];
            var isDevelopment = string.Equals(
                environment,
                "Development",
                StringComparison.OrdinalIgnoreCase);
            var isIsolatedLoopback = allowIsolatedLoopback &&
                Uri.TryCreate(configured, UriKind.Absolute, out var localRoot) &&
                localRoot.Scheme == Uri.UriSchemeHttp &&
                (string.Equals(localRoot.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                 System.Net.IPAddress.TryParse(localRoot.Host, out var address) &&
                 System.Net.IPAddress.IsLoopback(address));

            if (!Uri.TryCreate(configured, UriKind.Absolute, out var root) ||
                root.Scheme != Uri.UriSchemeHttps &&
                (!isDevelopment && !isIsolatedLoopback && !(PilotMode.IsEnabled && root.IsLoopback) || root.Scheme != Uri.UriSchemeHttp))
                throw new UserFriendlyException(
                    "Online payment is temporarily unavailable.",
                    "The customer website address has not been configured correctly.");

            return root;
        }

        private static void EnsureSameCheckoutPlacement(
            DirectOnyxCheckoutIntent intent,
            int? recruiterCustomerId,
            string inviteCode)
        {
            var normalizedInviteCode = string.IsNullOrWhiteSpace(inviteCode)
                ? null
                : ProgrammeInvitationResolver.NormalizeCode(inviteCode);
            if (intent.RecruiterCustomerId == recruiterCustomerId &&
                string.Equals(intent.InviteCode, normalizedInviteCode, StringComparison.Ordinal))
                return;

            throw new UserFriendlyException(
                "An Onyx payment is already awaiting completion.",
                "Complete the existing checkout. Contact the club team if its network placement is incorrect.");
        }

        private async Task<YocoCheckout> CreateYocoCheckoutAsync(
            HostedPaymentCheckout paymentCheckout,
            string referenceMetadataKey,
            string purpose,
            string description,
            string programme)
        {
            var clientRootAddress = GetClientRootAddress(
                paymentCheckout is AQGreenJoiningCheckout &&
                await _v2JoiningGate.IsEnabledAsync(paymentCheckout.TenantId));
            var query = $"payment={{0}}&programme={Uri.EscapeDataString(programme)}";
            return await _yocoCheckoutGateway.CreateAsync(new CreateYocoCheckout
            {
                ReferenceId = paymentCheckout.Id,
                ReferenceMetadataKey = referenceMetadataKey,
                Purpose = purpose,
                Amount = paymentCheckout.Amount,
                Currency = paymentCheckout.Currency,
                Description = description,
                SuccessUrl = new Uri(clientRootAddress, $"member/programmes?{string.Format(query, "success")}").ToString(),
                CancelUrl = new Uri(clientRootAddress, $"member/programmes?{string.Format(query, "cancelled")}").ToString(),
                FailureUrl = new Uri(clientRootAddress, $"member/programmes?{string.Format(query, "failed")}").ToString()
            });
        }

        private static ProgrammeCheckoutDto MapCheckout(HostedPaymentCheckout checkout) =>
            new ProgrammeCheckoutDto
            {
                CheckoutId = checkout.Id,
                Amount = checkout.Amount,
                Currency = checkout.Currency,
                CheckoutUrl = checkout.CheckoutUrl
            };

        private async Task ValidateCompanyCheckoutDestinationAsync(int tenantId, int customerId, Guid areaId, Guid scopeId, AQGreenCompanyRoot rootHint)
        {
            // Keep the outer customer/checkout locks and Serializable write unit.
            // D10 must observe the committed Area after the lock wait, before any
            // consent or checkout writes. Refuse a stale outer snapshot.
            using var read = _unitOfWorkManager.Begin(new UnitOfWorkOptions { Scope = TransactionScopeOption.RequiresNew,
                IsTransactional = true, IsolationLevel = IsolationLevel.ReadCommitted });
            using (_unitOfWorkManager.Current.SetTenantId(tenantId))
            {
                var current = await _customerRepository.GetAll().AsNoTracking().SingleOrDefaultAsync(c =>
                    c.Id == customerId && c.TenantId == tenantId && c.UserId == AbpSession.UserId && c.IsActive);
                if (current?.AreaId != areaId)
                    throw new UserFriendlyException("Your Area assignment changed. Reload before starting payment.");
                var root = await CompanyRootResolver.FindEligibleRootAsync(tenantId, scopeId);
                if (root == null || root.ParticipantId != rootHint.ParticipantId || root.Customer.Id != rootHint.Customer.Id ||
                    root.Customer.AreaId != rootHint.Customer.AreaId)
                    throw CompanyCheckoutDestinationUnavailable();
                await _v2JoiningGate.ValidateCompanyAdmissionAsync(tenantId, customerId, areaId, root.Customer.Id, root.Customer.AreaId.Value);
                await read.CompleteAsync();
            }
        }

        private static UserFriendlyException CompanyCheckoutDestinationUnavailable() =>
            new UserFriendlyException("The selected AQGreen network is no longer eligible for checkout.",
                "Contact the club team before starting payment.");

        private Task<AQGreenRecruitmentAttribution> FindCompanyRegistrationAsync(EntryParticipation entry) =>
            RecruitmentAttributions.FirstOrDefaultAsync(a => a.TenantId == entry.TenantId && a.ParticipantId == entry.Id &&
                a.AttributionKind == AQGreenRecruitmentAttributionKind.CompanyAdmission);

        private async Task EnsureNoLegacyAQGreenMembershipAsync(Customer customer)
        {
            if (!customer.MembershipId.HasValue)
                return;

            Membership assignedMembership;
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MayHaveTenant))
            {
                assignedMembership = await _membershipRepository.FirstOrDefaultAsync(
                    customer.MembershipId.Value);
            }
            if (assignedMembership == null)
                throw new InvalidOperationException(
                    "AQGreen V2 admission cannot verify the existing membership assignment.");
            if (assignedMembership.MembershipType == MembershipType.AQGreen)
                throw new UserFriendlyException(
                    "Existing AQGreen membership requires reconciliation.",
                    "Contact the club team to reconcile your existing membership and joining evidence before V2 admission. Do not pay to join again.");
        }

        private async Task ClearLegacyProgrammeMembershipAssignmentAsync(
            Customer customer,
            MembershipType programmeMembershipType,
            string programmeName)
        {
            if (!customer.MembershipId.HasValue)
            {
                return;
            }

            Membership assignedMembership;
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MayHaveTenant))
            {
                assignedMembership = await _membershipRepository.FirstOrDefaultAsync(
                    customer.MembershipId.Value);
            }
            if (assignedMembership?.MembershipType != programmeMembershipType)
            {
                return;
            }

            customer.ChangeMembership(null);
            await _customerRepository.UpdateAsync(customer);
            Logger.Warn(
                $"Cleared legacy {programmeName} membership assignment tenant={customer.TenantId} customer={customer.Id}");
        }

        private async Task<RequestedRecruiterPlacement> ResolveRequestedRecruiterAsync(
            int? recruiterCustomerId,
            string inviteCode,
            string programmeKey,
            int customerId,
            int tenantId)
        {
            if (recruiterCustomerId.HasValue && !string.IsNullOrWhiteSpace(inviteCode))
            {
                throw InvalidRecruiter(
                    "Use either an invitation code or an inviting Club Member reference, not both.");
            }

            if (string.IsNullOrWhiteSpace(inviteCode))
                return new RequestedRecruiterPlacement(recruiterCustomerId, null);
            var placement = await _invitationResolver.ResolveForJoiningAsync(
                inviteCode,
                programmeKey,
                customerId,
                tenantId);
            return new RequestedRecruiterPlacement(
                placement.RecruiterCustomerId,
                placement);
        }

        private sealed class RequestedRecruiterPlacement
        {
            public int? RecruiterCustomerId { get; }
            public ProgrammeInvitationPlacement InvitationPlacement { get; }

            public RequestedRecruiterPlacement(
                int? recruiterCustomerId,
                ProgrammeInvitationPlacement invitationPlacement)
            {
                RecruiterCustomerId = recruiterCustomerId;
                InvitationPlacement = invitationPlacement;
            }
        }

        private async Task<Customer> GetCurrentActiveCustomerAsync()
        {
            var tenantId = GetRequiredTenantId("Programme participation is unavailable.");
            var userId = AbpSession.GetUserId();
            var customer = await _customerRepository.GetAllIncluding(
                    item => item.Area,
                    item => item.AreaAssignments)
                .FirstOrDefaultAsync(item => item.TenantId == tenantId && item.UserId == userId);
            if (customer == null)
            {
                throw new UserFriendlyException(
                    "Programme participation is unavailable.",
                    "No Club Member account is linked to your sign-in.");
            }

            if (!customer.IsActive)
            {
                throw new UserFriendlyException(
                    "Programme participation is unavailable.",
                    "Your Club Member account is inactive. Contact the club team for assistance.");
            }

            return customer;
        }

        private async Task<int> GetCurrentActiveCustomerIdAsync()
        {
            var tenantId = GetRequiredTenantId("Programme participation is unavailable.");
            var userId = AbpSession.GetUserId();
            var customer = await _customerRepository.GetAll()
                .AsNoTracking()
                .Where(item => item.TenantId == tenantId && item.UserId == userId)
                .Select(item => new { item.Id, item.IsActive })
                .FirstOrDefaultAsync();
            if (customer == null)
                throw new UserFriendlyException(
                    "Programme participation is unavailable.",
                    "No Club Member account is linked to your sign-in.");
            if (!customer.IsActive)
                throw new UserFriendlyException(
                    "Programme participation is unavailable.",
                    "Your Club Member account is inactive. Contact the club team for assistance.");
            return customer.Id;
        }

        private async Task<string> GetClubMemberNumberAsync(int? customerId)
        {
            if (!customerId.HasValue) return null;
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MayHaveTenant))
            {
                return await _customerRepository.GetAll()
                    .Where(customer => customer.Id == customerId.Value)
                    .Select(customer => customer.ClubMemberNumber)
                    .SingleOrDefaultAsync();
            }
        }

        private async Task<EntryParticipation> GetActiveEntryRecruiterAsync(
            int tenantId,
            int customerId,
            int recruiterCustomerId)
        {
            EnsureDifferentCustomers(customerId, recruiterCustomerId);
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MustHaveTenant))
            {
                var recruiter = await _entryParticipationRepository.FirstOrDefaultAsync(
                    participation =>
                        participation.TenantId == tenantId &&
                        participation.CustomerId == recruiterCustomerId &&
                        participation.Status == EntryParticipationStatus.Active);
                if (recruiter == null)
                {
                    throw InvalidRecruiter(
                        "The inviting Club Member is not currently participating in AQGreen.");
                }

                return recruiter;
            }
        }

        private async Task<OnyxParticipation> GetActiveOnyxRecruiterAsync(
            int tenantId,
            int customerId,
            int recruiterCustomerId)
        {
            EnsureDifferentCustomers(customerId, recruiterCustomerId);
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MustHaveTenant))
            {
                var recruiter = await _onyxParticipationRepository.FirstOrDefaultAsync(
                    participation =>
                        participation.TenantId == tenantId &&
                        participation.CustomerId == recruiterCustomerId &&
                        participation.Status == OnyxParticipationStatus.Active);
                if (recruiter == null)
                {
                    throw InvalidRecruiter(
                        "The inviting Club Member is not currently participating in Onyx.");
                }

                return recruiter;
            }
        }

        private async Task<Membership> GetCurrentOnyxMembershipAsync(int tenantId)
        {
            using (CurrentUnitOfWork.DisableFilter(AbpDataFilters.MayHaveTenant))
            {
                var membership = await _membershipRepository.GetAll()
                    .Where(item =>
                        item.IsActive &&
                        item.MembershipType == MembershipType.Onyx &&
                        (!item.TenantId.HasValue || item.TenantId == tenantId))
                    .OrderByDescending(item => item.TenantId.HasValue)
                    .FirstOrDefaultAsync();
                if (membership == null)
                {
                    throw new UserFriendlyException(
                        "Onyx participation is unavailable.",
                        "The Onyx programme has not been configured for this Area.");
                }

                return membership;
            }
        }

        private static void EnsureDifferentCustomers(int customerId, int recruiterCustomerId)
        {
            if (recruiterCustomerId <= 0)
            {
                throw InvalidRecruiter("Enter a valid inviting Club Member reference.");
            }

            if (customerId == recruiterCustomerId)
            {
                throw InvalidRecruiter("You cannot use yourself as the inviting Club Member.");
            }
        }

        private static void EnsureSameRecruiter(
            int? recordedRecruiterCustomerId,
            int? requestedRecruiterCustomerId,
            string programmeName)
        {
            if (recordedRecruiterCustomerId == requestedRecruiterCustomerId)
            {
                return;
            }

            throw new UserFriendlyException(
                $"{programmeName} participation already exists.",
                "The inviting Club Member cannot be changed through the joining form. Contact an administrator if the recorded placement is incorrect.");
        }

        private static UserFriendlyException InvalidRecruiter(string details)
        {
            return new UserFriendlyException("The network placement could not be accepted.", details);
        }

        private static ProgrammeParticipationDto Map(
            EntryParticipation participation,
            string recruiterClubMemberNumber)
        {
            var details = ProgrammeParticipationStatusPresenter.Describe(participation);
            var decision = participation.ApprovalDecisions
                .OrderByDescending(item => item.DecidedAt)
                .FirstOrDefault();
            return new ProgrammeParticipationDto
            {
                ProgrammeCode = RecruitmentProgrammeKeys.AQGreen,
                ProgrammeName = "AQGreen",
                StatusCode = participation.Status.ToString(),
                Status = details.Status,
                IsActive = details.IsActive,
                JoinedIndependently = participation.JoinedIndependently,
                RecruiterClubMemberNumber = recruiterClubMemberNumber,
                StartedAt = participation.StartedAt,
                ActivatedAt = participation.ActivatedAt,
                DecidedAt = decision?.DecidedAt,
                DecisionReason = decision?.Reason,
                NextPaymentAmount = details.NextPaymentAmount,
                NextPaymentDescription = details.NextPaymentDescription,
                Currency = participation.Currency,
                CanRecruitForThisProgramme = details.CanRecruit,
                JoiningSchedule = participation.JoiningPaymentSchedule,
                JoiningTotalAmount = participation.JoiningPaymentAmount > 0m
                    ? participation.JoiningPaymentAmount
                    : participation.RegistrationPaymentAmount +
                      participation.ActivationPaymentAmount,
                JoiningPaidAmount = GetJoiningPaidAmount(participation),
                JoiningOutstandingAmount = details.IsActive
                    ? 0m
                    : GetJoiningOutstandingAmount(participation),
                JoiningCompletedAt = participation.ActivatedAt,
                MonthlySubscriptionAmount = participation.MonthlyCommitmentAmount,
                MonthlyGracePeriodDays = participation.GracePeriodDays
            };
        }

        private static ProgrammeParticipationDto Map(
            OnyxParticipation participation,
            string recruiterClubMemberNumber)
        {
            var details = ProgrammeParticipationStatusPresenter.Describe(participation);
            var decision = participation.ApprovalDecisions
                .OrderByDescending(item => item.DecidedAt)
                .FirstOrDefault();
            return new ProgrammeParticipationDto
            {
                ProgrammeCode = RecruitmentProgrammeKeys.Onyx,
                ProgrammeName = "Onyx",
                StatusCode = participation.Status.ToString(),
                Status = details.Status,
                IsActive = details.IsActive,
                JoinedIndependently = participation.JoinedIndependently,
                RecruiterClubMemberNumber = recruiterClubMemberNumber,
                StartedAt = participation.StartedAt,
                ActivatedAt = participation.ActivatedAt,
                DecidedAt = decision?.DecidedAt,
                DecisionReason = decision?.Reason,
                NextPaymentAmount = details.NextPaymentAmount,
                NextPaymentDescription = details.NextPaymentDescription,
                Currency = participation.Currency,
                CanRecruitForThisProgramme = details.CanRecruit
            };
        }

        private static decimal GetJoiningPaidAmount(EntryParticipation participation)
        {
            if (participation.JoiningPaymentSchedule.HasValue)
                return participation.GetConfirmedJoiningAmount();
            return (participation.RegistrationPaymentId.HasValue
                    ? participation.RegistrationPaymentAmount
                    : 0m) +
                (participation.ActivationPaymentId.HasValue
                    ? participation.ActivationPaymentAmount
                    : 0m) +
                (participation.JoiningPaymentId.HasValue
                    ? participation.JoiningPaymentAmount
                    : 0m);
        }

        private static decimal GetJoiningOutstandingAmount(
            EntryParticipation participation)
        {
            var total = participation.JoiningPaymentAmount > 0m
                ? participation.JoiningPaymentAmount
                : participation.RegistrationPaymentAmount +
                  participation.ActivationPaymentAmount;
            return Math.Max(0m, total - GetJoiningPaidAmount(participation));
        }
    }
}
