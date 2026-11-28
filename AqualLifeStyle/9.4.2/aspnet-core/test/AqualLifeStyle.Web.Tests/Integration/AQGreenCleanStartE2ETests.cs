using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Transactions;
using Abp.Domain.Uow;
using Abp.Configuration;
using AqualLifeStyle.Authorization.Accounts;
using AqualLifeStyle.Authorization.Accounts.Dto;
using AqualLifeStyle.Authorization.Users;
using AqualLifeStyle.Configuration;
using AqualLifeStyle.Application.Admin.Customers;
using AqualLifeStyle.Application.Admin.Customers.Dto;
using AqualLifeStyle.Application.Admin.ProgrammeParticipations;
using AqualLifeStyle.Application.Admin.ProgrammeParticipations.Dto;
using AqualLifeStyle.Application.ProgrammeParticipations;
using AqualLifeStyle.Application.ProgrammeParticipations.Dto;
using AqualLifeStyle.Application.Recruitment;
using AqualLifeStyle.Domain.AQGreen;
using AqualLifeStyle.Domain.Areas;
using AqualLifeStyle.Domain.Onyx;
using AqualLifeStyle.Domain.Payments;
using AqualLifeStyle.Payments;
using AqualLifeStyle.Payments.Yoco;
using AqualLifeStyle.Tests.WebHost;
using Castle.MicroKernel.Registration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using Xunit;

namespace AqualLifeStyle.Web.Tests.Integration
{
    public sealed partial class AQGreenV2ContinuousFreshNetworkE2ETests
    {
        // Synthetic independent inputs and a fake provider. This verifies the real
        // PostgreSQL/application flow, not human acceptance or Yoco delivery.
        [IsolatedPostgreSqlFact]
        public async Task CleanStart_EmptyTenantCommissions_ExplicitRootThenSixInvitedMembers_SpilloverAndReplay()
        {
            await AssertFreshPostgreSqlDatabaseAsync();LoginAsDefaultTenantAdmin();
            string currentSchemaDigest;
            using(var schemaUow=Resolve<IUnitOfWorkManager>().Begin(new UnitOfWorkOptions{Scope=TransactionScopeOption.RequiresNew,
                IsTransactional=true,IsolationLevel=IsolationLevel.RepeatableRead}))
            {currentSchemaDigest=(await Resolve<IAQGreenReconciliationEvidenceSnapshot>().CaptureAsync()).SourceSchemaVersion;
                await schemaUow.CompleteAsync();}
            // Verify the production preflight rejects the pending independent-root
            // migrations, then restore the test database to its supported head
            // before commissioning synthetic D10 evidence against that schema.
            await UsingDbContextAsync(c=>c.GetService<IMigrator>().MigrateAsync("20261021051549_AddAQGreenSalesEvidenceInvalidation"));
            using(var beforeStage=Resolve<AqualLifeStyle.EntityFrameworkCore.AqualLifeStyleDbContext>())
                Should.Throw<InvalidOperationException>(()=>AqualLifeStyle.EntityFrameworkCore.DatabaseReleasePreflight.Verify(beforeStage));
            await UsingDbContextAsync(c=>c.Database.MigrateAsync());
            using(var migratedContext=Resolve<AqualLifeStyle.EntityFrameworkCore.AqualLifeStyleDbContext>())
                AqualLifeStyle.EntityFrameworkCore.DatabaseReleasePreflight.Verify(migratedContext);
            AqualLifeStyle.Domain.AQGreen.AQGreenReconciliationSourceBoundary migratedBoundary;
            using (var migratedBoundaryUow = Resolve<IUnitOfWorkManager>().Begin(new UnitOfWorkOptions
            { Scope = TransactionScopeOption.RequiresNew, IsTransactional = true, IsolationLevel = IsolationLevel.RepeatableRead }))
            {
                migratedBoundary = await Resolve<IAQGreenReconciliationEvidenceSnapshot>().CaptureAsync();
                await migratedBoundaryUow.CompleteAsync();
            }
            migratedBoundary.SourceSchemaVersion.ShouldBe(currentSchemaDigest);
            migratedBoundary.SourceSchemaVersion.ShouldBe(AQGreenD10BackendSuccessor.VerifiedHistoricalCountSchemaSha256);
            var area=await UsingDbContextAsync(async c=>await (from a in c.AreaAdminAssignments join r in c.Areas
                on a.AreaId equals r.Id where a.TenantId==1 && a.UserId==AbpSession.UserId && !a.RevokedAt.HasValue && r.IsActive select r.Id).FirstAsync());
            var (x,clean)=AQGreenCleanStartCommissioningTests.Create();var config=AQGreenD10SyntheticEvidence.Configuration();
            config["RENDER_GIT_COMMIT"] = new string('a', 40);
            AQGreenCleanStartCommissioningTests.OwnerAttest(clean);
            AQGreenCleanStartCommissioningTests.PostReset(x,clean);
            var resetBoundary=x.Decision.CleanStartResetBoundaryUtc.Value;
            config["App:FinancialOperations:Enabled"]="true";
            config["App:BackgroundJobs:Enabled"]="false";
            config["App:AutomaticPayouts:Enabled"]="false";
            config["Bird:Enabled"]="true";
            config["Yoco:Mode"]="live";
            x.Decision.RequiredConfigurationDigest=AQGreenD10Commissioning.ConfigurationDigest(config);
            x.Decision.CleanStartRootCustomerId=null;
            x.Decision.CleanStartRootSelectionPolicy=AQGreenD10Decision.HostSelectRootAfterRegistration;
            x.Decision.AuthorizedAreaIds=new[]{area};
            var historical=await SeedLeanMemberIdentityAsync(area,"owner-attested-retired");
            var oldPaymentId=await UsingDbContextAsync(async c=>
            {
                var started=resetBoundary.AddDays(-3);
                var terms=EntryProgrammeTerms.CreateSingleJoiningPayment("synthetic-owner-retirement",started.AddDays(-1),1200,600,7);
                var p=EntryParticipation.StartIndependently(1,historical.CustomerId,terms,started);
                var payment=MemberPayment.CreatePending(1,historical.CustomerId,MemberPaymentPurpose.AQGreenJoining,1200,"YOCO","SYNTHETIC-RETIRED-PAYMENT",started);
                payment.Confirm(started.AddMinutes(1));p.ApplyConfirmedJoiningPayment(payment);p.ApproveByAdministrator(AbpSession.UserId.Value,started.AddMinutes(2));
                p.IsDeleted=true;p.DeletionTime=clean.ResetAtUtc;
                var checkout=AQGreenJoiningCheckout.Create(1,p.Id,historical.CustomerId,AQGreenJoiningPaymentSchedule.Full,AQGreenJoiningPaymentStage.Full,1200,"ZAR",started);
                checkout.RecordCheckout("SYNTHETIC-RETIRED-CHECKOUT","https://payments.example.test/retired",started);checkout.Complete(payment.Id,started.AddMinutes(1));
                c.EntryParticipations.Add(p);c.MemberPayments.Add(payment);c.AQGreenJoiningCheckouts.Add(checkout);
                c.YocoWebhookReceipts.Add(YocoWebhookReceipt.Record(1,"SYNTHETIC-RETIRED-EVENT",payment.ExternalReference,checkout.ProviderCheckoutId,
                    AQGreenD10SyntheticEvidence.Hash("synthetic-payload"),YocoCheckoutProgramme.AQGreen,checkout.Id,started.AddMinutes(1)));
                await c.SaveChangesAsync();return payment.Id;
            });
            AQGreenCleanStartState retained;
            using(var uow=Resolve<IUnitOfWorkManager>().Begin(new UnitOfWorkOptions{Scope=TransactionScopeOption.RequiresNew,IsTransactional=true,IsolationLevel=IsolationLevel.RepeatableRead}))
            {var reader=Resolve<IAQGreenReconciliationEvidenceSnapshot>();await reader.CaptureAsync();retained=await reader.CaptureCleanStartAsync(1,resetBoundary,clean.ResetId);await uow.CompleteAsync();}
            retained.ProtectedPaymentCount.ShouldBe(4);
            // A test-only durable marker models the committed operator receipt.
            // The actual reset SQL and conservation checks execute separately on PG18.4.
            await UsingDbContextAsync(async c=>await c.Database.ExecuteSqlRawAsync("""
                WITH undo AS (SELECT jsonb_build_object() AS value), receipt AS
                (SELECT jsonb_build_object('resetId','SYNTHETIC-CLEAN-START','undoDigest',encode(sha256(convert_to(value::text,'UTF8')),'hex'),
                  'resetAt',{0}::timestamptz,'boundary',{1}::timestamptz,
                  'boundaryPolicy','OWNER_AUTHORIZED_PROSPECTIVE_UTC_V1','boundaryAuthorizationDigest',{6}::text,
                  'paymentAdmissionMode','OWNER_ATTESTED_TEST_ONLY_V1','ownerTestOnlyAttestationDigest',{2}::text,
                  'providerModeVerification','NOT_INDEPENDENTLY_VERIFIED','paymentEvidenceDigest',{3}::text,
                  'tenantFinancialRecordsDigest',{4}::text,'protectedPaymentCount',{5}::bigint,
                  'databaseIdentity',(SELECT encode(sha256(convert_to(system_identifier::text||'|'||current_database()||'|'||
                    (SELECT oid::text FROM pg_database WHERE datname=current_database()),'UTF8')),'hex') FROM pg_control_system())) AS value FROM undo)
                INSERT INTO "AbpAuditLogs"("TenantId","ServiceName","MethodName","Parameters","ReturnValue","ExecutionTime","ExecutionDuration")
                SELECT 1,'AQGreen.CleanStart','ArchiveDisposableTests',jsonb_build_object('resetId','SYNTHETIC-CLEAN-START',
                  'receiptDigest',encode(sha256(convert_to(receipt.value::text,'UTF8')),'hex'))::text,
                  jsonb_build_object('receipt',receipt.value,'undo',undo.value)::text,{0},0 FROM undo,receipt
                """,clean.ResetAtUtc,resetBoundary,clean.OwnerTestOnlyAttestationDigest,retained.PaymentEvidenceDigest,retained.TenantFinancialRecordsDigest,retained.ProtectedPaymentCount.Value,clean.BoundaryAuthorizationDigest));
            using(var uow=Resolve<IUnitOfWorkManager>().Begin(new UnitOfWorkOptions{Scope=TransactionScopeOption.RequiresNew,
                IsTransactional=true,IsolationLevel=IsolationLevel.RepeatableRead}))
            {
                var reader=Resolve<IAQGreenReconciliationEvidenceSnapshot>();var boundary=await reader.CaptureAsync();
                clean.State=await reader.CaptureCleanStartAsync(1,resetBoundary,clean.ResetId);
                clean.State.PopulationCount.ShouldBe(1);clean.State.ArchivedCount.ShouldBe(1);clean.State.ProtectedPaymentCount.ShouldBe(4);
                clean.HistoricalFinancialRecordsDigest=clean.State.ResetTenantFinancialRecordsDigest;
                clean.AdmitsPreservedState(clean.State).ShouldBeTrue();
                clean.DatabaseIdentityDigest=x.Decision.RequiredDatabaseIdentityDigest=boundary.SourceDatabaseIdentityEvidence;
                clean.SchemaDigest=x.Decision.RequiredSchemaDigest=boundary.SourceSchemaVersion;
                x.Decision.RequiredAssemblyDigest=boundary.SourceAssemblyDigest;
                x.Decision.RequiredRuntimeAssemblyDigest=AQGreenD10Runtime.RuntimeAssemblyDigest(boundary.SourceAssemblyDigest);
                await uow.CompleteAsync();
            }
            AQGreenD10BackendSuccessor.Accept(x.Decision, migratedBoundary, config).ShouldBeTrue();
            AQGreenCleanStartCommissioningTests.Sign(x,clean);
            PostResetOperatorTransportTests.Install(config,x.Decision,x.Authority,clean);
            var source=new CleanStartTestSource{Current=new AqualLifeStyle.Web.Host.Startup.AQGreenD10OperatorEvidenceSource(config).Read()};
            var key=Guid.NewGuid().ToString("N");
            IocManager.IocContainer.Register(Component.For<IConfiguration>().Instance(config).Named("clean-config-"+key).IsDefault(),
                Component.For<IAQGreenD10CommissioningSource>().Instance(source).Named("clean-source-"+key).IsDefault(),
                Component.For<IAQGreenPlacementV2JoiningGate>().ImplementedBy<AQGreenD10JoiningGate>().Named("clean-joining-"+key).LifestyleTransient().IsDefault(),
                Component.For<IAQGreenPlacementV2ApprovalGate>().ImplementedBy<AQGreenD10ApprovalGate>().Named("clean-approval-"+key).LifestyleTransient().IsDefault(),
                Component.For<IAQGreenPlacementV2ProgressGate>().ImplementedBy<AQGreenD10ProgressGate>().Named("clean-progress-"+key).LifestyleTransient().IsDefault(),
                Component.For<IYocoCheckoutGateway>().Instance(new LeanMvpCheckoutGateway()).Named("clean-gateway-"+key).IsDefault());
            var runtime=Resolve<AQGreenD10Runtime>();await runtime.VerifyStartupAsync();
            var gapCustomer=await SeedLeanMemberIdentityAsync(area,"forbidden-retirement-gap");
            var gapId=await UsingDbContextAsync(async c=>
            {
                var p=EntryParticipation.StartIndependently(1,gapCustomer.CustomerId,
                    EntryProgrammeTerms.CreateSingleJoiningPayment("synthetic-gap",clean.ResetAtUtc.AddDays(-1),1200,600,7),resetBoundary.AddMinutes(1));
                p.IsDeleted=true;c.EntryParticipations.Add(p);await c.SaveChangesAsync();return p.Id;
            });
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyStartupAsync()))
                .Message.ShouldBe("D10_UNAUTHORIZED_RESET_TO_COMMISSIONING_POPULATION");
            await UsingDbContextAsync(async c=>{c.EntryParticipations.Remove(await c.EntryParticipations.IgnoreQueryFilters().SingleAsync(p=>p.Id==gapId));});
            // Root-unbound release must not adopt a populated prospective network.
            var unauthorized=await SeedLeanMemberIdentityAsync(area,"not-authorized-root");
            var unauthorizedId=await UsingDbContextAsync(async c=>
            {
                var p=EntryParticipation.StartIndependently(1,unauthorized.CustomerId,
                    EntryProgrammeTerms.CreateSingleJoiningPayment("synthetic-invalid-root",DateTime.UtcNow.AddDays(-1),1200,600,7),DateTime.UtcNow);
                c.EntryParticipations.Add(p);await c.SaveChangesAsync();return p.Id;
            });
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyStartupAsync()))
                .Message.ShouldBe("D10_CLEAN_START_AUTHORIZED_ROOT_REQUIRED");
            await UsingDbContextAsync(async c=>{c.EntryParticipations.Remove(await c.EntryParticipations.SingleAsync(p=>p.Id==unauthorizedId));});
            await runtime.VerifyStartupAsync();
            await Should.ThrowAsync<InvalidOperationException>(()=>runtime.EnsureFinancialWorkersAsync());
            LoginAsHostAdmin();
            config[YocoCutoverOptions.Prefix+"Enabled"]="true";
            config[YocoCutoverOptions.Prefix+"OperatorUserId"]=AbpSession.UserId.Value.ToString();
            var store=Resolve<IYocoCutoverStore>();
            var merchant=new SyntheticEmptyReconciliation(AbpSession.UserId.Value);
            void InstallMerchant()
            {
                var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(merchant.Read().Item1);
                var p=YocoCutoverOptions.Prefix;
                config[p+"ReconciliationPath"]="environment:"+p+"ReconciliationJsonBase64";
                config[p+"ReconciliationJsonBase64"]=Convert.ToBase64String(bytes);
                config[p+"ReconciliationSha256"]=YocoCutoverService.Hash(bytes);
            }
            InstallMerchant();
            var cutover=new YocoCutoverService(store,null,null,new YocoCutoverReconciliationSource(config),config,
                new YocoCutoverReleaseGate(runtime));
            await cutover.SetPhaseAsync("Replay");
            var originalExpiry=x.Authority.ExpiresAtUtc;
            x.Authority.ExpiresAtUtc=DateTime.UtcNow.AddMilliseconds(-1);
            AQGreenCleanStartCommissioningTests.Sign(x,clean);
            source.Current=AQGreenD10Commissioning.BindCleanStartVerified(x.Decision,x.Authority,clean);
            await runtime.VerifyStartupAsync(); // Expired unused authority is an available, nonfinancial hold.
            await runtime.VerifySelectedStartupAsync(1);
            (await Should.ThrowAsync<InvalidOperationException>(()=>cutover.SetPhaseAsync("Normal"))).Message.ShouldBe("D10_AUTHORITY_EXPIRED");
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.ForTenantAsync(1,true))).Message.ShouldBe("D10_AUTHORITY_EXPIRED");
            PostResetOperatorTransportTests.Install(config,x.Decision,x.Authority,clean);
            // A production host is intentionally refused while the independent-root
            // schema migrations are pending. Expired-authority behavior is exercised
            // in-process here; fresh-process readiness is verified after migration 57.
            // Even a complete-looking in-flight Normal cannot waive expiry. The
            // separate read sees only Replay and the owning transaction rolls back.
            (await Should.ThrowAsync<InvalidOperationException>(()=>store.TransactAsync(async pending=>
            {
                var at=x.Authority.ExpiresAtUtc.AddTicks(-1);
                pending.Phase="Normal";pending.PhaseEvidence.Add(new(){Phase="Normal",OperatorUserId=AbpSession.UserId.Value,
                    CommittedAtUtc=new DateTimeOffset(at),AdmissionKind=YocoCutoverPhaseEvidence.EmptyProspectiveV2,
                    AdmissionEvidenceDigest=new string('a',64),D10Activation=source.Current.CreateActivationReceipt(at)});
                await runtime.ForTenantAsync(1,true);return true;
            }))).Message.ShouldBe("D10_AUTHORITY_EXPIRED");
            (await store.ReadCommittedControlAsync()).Phase.ShouldBe("Replay");
            x.Authority.ExpiresAtUtc=originalExpiry;AQGreenCleanStartCommissioningTests.Sign(x,clean);
            PostResetOperatorTransportTests.Install(config,x.Decision,x.Authority,clean);
            source.Current=AQGreenD10Commissioning.BindCleanStartVerified(x.Decision,x.Authority,clean);
            var current=source.Current;var effective=x.Decision.V2EffectiveAtUtc;
            x.Decision.V2EffectiveAtUtc=x.Authority.V2EffectiveAtUtc=DateTime.UtcNow.AddHours(1);
            AQGreenCleanStartCommissioningTests.Sign(x,clean);
            source.Current=AQGreenD10Commissioning.BindCleanStartVerified(x.Decision,x.Authority,clean);
            await runtime.VerifySelectedStartupAsync(1); // Valid future cutover is ready to be held, not authorized to write.
            (await Should.ThrowAsync<InvalidOperationException>(()=>cutover.SetPhaseAsync("Normal"))).Message.ShouldBe("D10_CUTOVER_WRITE_FENCE");
            (await cutover.StatusAsync()).Phase.ShouldBe("Replay");
            source.Current=current;
            x.Decision.V2EffectiveAtUtc=x.Authority.V2EffectiveAtUtc=effective;
            AQGreenCleanStartCommissioningTests.Sign(x,clean);
            merchant.Reviewed=false;InstallMerchant();
            (await Should.ThrowAsync<InvalidOperationException>(()=>cutover.SetPhaseAsync("Normal"))).Message.ShouldBe("YOCO_RELEASE_RECONCILIATION_REQUIRED");
            (await cutover.StatusAsync()).Phase.ShouldBe("Replay");
            merchant.Reviewed=true;InstallMerchant();
            var serverRoot=config["App:ServerRootAddress"];config["App:ServerRootAddress"]="https://changed.example.test";
            (await Should.ThrowAsync<InvalidOperationException>(()=>cutover.SetPhaseAsync("Normal"))).Message.ShouldBe("D10_CONFIGURATION_MISMATCH");
            config["App:ServerRootAddress"]=serverRoot;
            // An explicitly selected invalid manifest must not fall back to the
            // empty-launch path, even though this fixture has no captured work.
            var selectedPin=config[YocoCutoverOptions.Prefix+"ReconciliationSha256"];
            config[YocoCutoverOptions.Prefix+"ReconciliationSha256"]=new string('a',64);
            (await Should.ThrowAsync<InvalidOperationException>(()=>cutover.SetPhaseAsync("Normal"))).Message.ShouldBe("YOCO_RECONCILIATION_PIN_CHANGED");
            config[YocoCutoverOptions.Prefix+"ReconciliationSha256"]=selectedPin;
            // Owner-approved first-launch scope is explicit: no selected merchant
            // manifest, atomically empty inbox and no prospective V2 work.
            config[YocoCutoverOptions.Prefix+"ReconciliationPath"]=null;
            config[YocoCutoverOptions.Prefix+"ReconciliationSha256"]=null;
            config[YocoCutoverOptions.Prefix+"ReconciliationJsonBase64"]=null;
            // A bounded test-only authorization really expires on the wall clock;
            // every remaining member/payment/approval/progress operation is later.
            x.Authority.ExpiresAtUtc=DateTime.UtcNow.AddSeconds(90);
            AQGreenCleanStartCommissioningTests.Sign(x,clean);
            PostResetOperatorTransportTests.Install(config,x.Decision,x.Authority,clean);
            source.Current=new AqualLifeStyle.Web.Host.Startup.AQGreenD10OperatorEvidenceSource(config).Read();
            await cutover.SetPhaseAsync("ReceiveOnly");
            await cutover.SetPhaseAsync("Replay");
            await cutover.SetPhaseAsync("Normal");
            var normal=await cutover.StatusAsync();normal.Phase.ShouldBe("Normal");
            var admission=normal.PhaseEvidence.Last();admission.AdmissionKind.ShouldBe(YocoCutoverPhaseEvidence.EmptyProspectiveV2);
            admission.AdmissionEvidenceDigest.Length.ShouldBe(64);admission.ReconciliationDigest.ShouldBeNull();
            admission.D10Activation.ShouldNotBeNull();
            admission.D10Activation.ActivatedAtUtc.ShouldBeLessThan(x.Authority.ExpiresAtUtc);
            var wait=x.Authority.ExpiresAtUtc-DateTime.UtcNow;
            if(wait>TimeSpan.Zero)await Task.Delay(wait+TimeSpan.FromMilliseconds(50));
            Should.Throw<InvalidOperationException>(()=>source.Current.EnsureCurrent(DateTime.UtcNow)).Message.ShouldBe("D10_AUTHORITY_EXPIRED");
            // Rehydrate the pinned authority and a new transient runtime, exactly
            // as startup does; no cached in-memory success is carried forward.
            source.Current=new AqualLifeStyle.Web.Host.Startup.AQGreenD10OperatorEvidenceSource(config).Read();
            runtime=Resolve<AQGreenD10Runtime>();await runtime.VerifyStartupAsync();
            var rootAddress=config["App:ServerRootAddress"];config["App:ServerRootAddress"]="https://drift.example.test";
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyStartupAsync())).Message.ShouldBe("D10_CONFIGURATION_MISMATCH");
            config["App:ServerRootAddress"]=rootAddress;
            config["App:AutomaticPayouts:Enabled"]="true";
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyStartupAsync())).Message.ShouldBe("YOCO_CUTOVER_AUTOMATION_MUST_BE_HELD");
            config["App:AutomaticPayouts:Enabled"]="false";
            await runtime.VerifyStartupAsync();
            var activatedSource=source.Current;source.Current=null;
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyStartupAsync()))
                .Message.ShouldBe("D10_AUTHORITY_MISSING_FOR_COMMITTED_ACTIVATION");
            source.Current=activatedSource;
            // The process restart proof runs once the migration-56 schema is
            // applied below; the host must reject this still-pending state.
            var businessLease=await store.EnterBusinessAsync();
            try
            {
            using var businessScope=YocoCutoverDispatch.EnterBusiness();
            // New V1 financial activity on an old shared Customer is not a change
            // to the accepted historical reset facts and must not freeze V2.
            await UsingDbContextAsync(async c=>
            {
                var now=DateTime.UtcNow;
                var v1=MemberPayment.CreatePending(1,historical.CustomerId,MemberPaymentPurpose.SavingsContribution,250,"SYNTHETIC-V1","SYNTHETIC-V1-CONTINUING",now);
                v1.Confirm(now);c.MemberPayments.Add(v1);
            });
            using(var uow=Resolve<IUnitOfWorkManager>().Begin(new UnitOfWorkOptions{Scope=TransactionScopeOption.RequiresNew,IsTransactional=true,IsolationLevel=IsolationLevel.RepeatableRead}))
            {
                var reader=Resolve<IAQGreenReconciliationEvidenceSnapshot>();await reader.CaptureAsync();
                var afterV1=await reader.CaptureCleanStartAsync(1,resetBoundary,clean.ResetId);
                afterV1.PaymentEvidenceDigest.ShouldNotBe(clean.State.PaymentEvidenceDigest);
                await uow.CompleteAsync();
            }
            await runtime.VerifyStartupAsync();
            // This uses actual registration/verification after valid commissioning,
            // not a pre-created root Customer. Synthetic provider/source authority
            // remains test-only; this is not merchant acceptance or live delivery.
            var root=await RegisterCleanStartCustomerAsync(area,"after-launch-root");
            var other=await RegisterCleanStartCustomerAsync(area,"other-registered-customer");
            // A Tenant administrator cannot nominate or create the root.
            LoginAsDefaultTenantAdmin();
            await Should.ThrowAsync<Abp.Authorization.AbpAuthorizationException>(()=>InUnitOfWorkAsync(()=>
                Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(new CleanStartRootInput{TenantId=1,CustomerId=root.CustomerId,Reason="Synthetic Host-selected first root"})));
            LoginAsHostAdmin();var request=new CleanStartRootInput{TenantId=1,CustomerId=root.CustomerId,Reason="Synthetic Host-selected first root"};
            (await Should.ThrowAsync<InvalidOperationException>(()=>InUnitOfWorkAsync(()=>
                Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(new CleanStartRootInput{TenantId=1,Reason=request.Reason}))))
                .Message.ShouldBe("D10_CLEAN_START_ROOT_CUSTOMER_REQUIRED_OR_MISMATCHED");
            var attempts=await Task.WhenAll(new[]{root,other}.Select(candidate=>Task.Run(async ()=>
            {
                try
                {
                    var id=await InUnitOfWorkAsync(()=>Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(
                        new CleanStartRootInput{TenantId=1,CustomerId=candidate.CustomerId,Reason=request.Reason}));
                    return (Customer:candidate,Id:(Guid?)id);
                }
                catch(InvalidOperationException e)
                {
                    e.Message.ShouldBe("D10_CLEAN_START_ROOT_POPULATION_NOT_EMPTY");
                    return (Customer:candidate,Id:(Guid?)null);
                }
            })));
            var winner=attempts.Where(a=>a.Id.HasValue).ShouldHaveSingleItem();
            root=winner.Customer;var rootId=winner.Id.Value;request.CustomerId=root.CustomerId;
            (await InUnitOfWorkAsync(()=>Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(request))).ShouldBe(rootId);
            root=root with{ParticipationId=rootId};await AssertAwaitingApprovalOrPaymentAsync(rootId);
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.VerifyEmptyProspectiveLaunchAsync()))
                .Message.ShouldBe("D10_PROSPECTIVE_WORK_REQUIRES_RECONCILIATION");
            (await Should.ThrowAsync<AQGreenPlacementConflictException>(()=>ApproveAsync(rootId)))
                .Message.ShouldBe("AQGreen approval requires a fully satisfied joining obligation.");
            await ConfirmJoiningPaymentAsync(root);await AssertAwaitingApprovalAsync(rootId);
            await UsingDbContextAsync(async c=>
            {
                var cover=await c.AQGreenFuneralCoverEntitlements.SingleAsync(e=>e.CustomerId==root.CustomerId);
                cover.FuneralCoverAmount.ShouldBe(30000m);
            });
            (await Should.ThrowAsync<InvalidOperationException>(()=>InUnitOfWorkAsync(()=>
                Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(new CleanStartRootInput{TenantId=1,CustomerId=unauthorized.CustomerId,Reason="Synthetic attempted replacement"}))))
                .Message.ShouldBe("D10_CLEAN_START_ROOT_POPULATION_NOT_EMPTY");
            LoginAsHostAdmin();await ApproveAsync(rootId);await AssertActiveApprovalAsync(root,true);
            var children=new System.Collections.Generic.List<ParticipantFixture>();
            for(var i=0;i<6;i++)
            {
                string code;
                using(AbpSession.Use(1,root.UserId)) code=(await InUnitOfWorkAsync(()=>Resolve<IProgrammeInvitationAppService>().GetMyInvitationsAsync())).Invitations.Single().Code;
                var child=await SeedLeanMemberIdentityAsync(area,"clean-start-invite-"+i);
                using(AbpSession.Use(1,child.UserId))
                {
                    await InUnitOfWorkAsync(()=>StartLeanAsync(new StartEntryParticipationInput{InviteCode=code}));
                    var participantId=await UsingDbContextAsync(async c=>await c.EntryParticipations.Where(p=>p.TenantId==1 &&
                        p.CustomerId==child.CustomerId).Select(p=>p.Id).SingleAsync());
                    child=child with{ParticipationId=participantId,SponsorParticipationId=rootId};
                }
                await ConfirmJoiningPaymentAsync(child);await AssertAwaitingApprovalAsync(child.ParticipationId);
                LoginAsHostAdmin();await ApproveAsync(child.ParticipationId);await ApproveAsync(child.ParticipationId);
                children.Add(child);
            }
            await UsingDbContextAsync(async c=>
            {
                var rows=await c.AQGreenNetworkPlacements.Where(p=>p.TenantId==1).ToListAsync();rows.Count.ShouldBe(7);
                rows.Count(p=>p.PlacementParentParticipantId==rootId).ShouldBe(5);
                rows.Single(p=>p.ParticipantId==children[5].ParticipationId).PlacementParentParticipantId.ShouldBe(children[0].ParticipationId);
                (await c.EntryWeeklyCommissions.CountAsync()).ShouldBe(0);
            });
            await runtime.VerifyStartupAsync();
            // A fresh Production child process must be able to start on the
            // migrated schema. Release only this test's long-lived business
            // advisory lease while it starts, then reacquire for joining.
            await businessLease.DisposeAsync();businessLease=null;
            await AqualLifeStyle.Tests.EntityFrameworkCore.D10ActivationRestartProof.VerifyAsync(
                await UsingDbContextAsync(c=>Task.FromResult(c.Database.GetConnectionString())),config);
            businessLease=await store.EnterBusinessAsync();
            // Independent intent has its own durable member/time fact; neither
            // omission nor a conflicting invitation can manufacture that fact.
            var newRoots=new System.Collections.Generic.List<ParticipantFixture>();
            for(var i=0;i<2;i++)
            {
                var applicant=await RegisterCleanStartCustomerAsync(area,"independent-root-"+i,expectEmptyNetwork:false);
                using(AbpSession.Use(1,applicant.UserId))
                {
                    await Should.ThrowAsync<Abp.UI.UserFriendlyException>(()=>InUnitOfWorkAsync(() =>
                        StartLeanAsync(new StartEntryParticipationInput())));
                    await Should.ThrowAsync<Abp.UI.UserFriendlyException>(()=>InUnitOfWorkAsync(() =>
                        StartLeanAsync(new StartEntryParticipationInput{InviteCode="INVALID",RequestIndependentRoot=true})));
                    await InUnitOfWorkAsync(()=>StartLeanAsync(new StartEntryParticipationInput{RequestIndependentRoot=true}));
                    var id=await UsingDbContextAsync(async c=>await c.EntryParticipations
                        .Where(p=>p.TenantId==1 && p.CustomerId==applicant.CustomerId).Select(p=>p.Id).SingleAsync());
                    applicant=applicant with{ParticipationId=id};
                }
                LoginAsDefaultTenantAdmin();
                await Should.ThrowAsync<AQGreenPlacementConflictException>(()=>ApproveAsync(applicant.ParticipationId));
                await ConfirmJoiningPaymentAsync(applicant);await AssertAwaitingApprovalAsync(applicant.ParticipationId);
                newRoots.Add(applicant);
            }
            LoginAsDefaultTenantAdmin();
            await Task.WhenAll(newRoots.Select(applicant=>Task.Run(()=>ApproveAsync(applicant.ParticipationId))));
            foreach(var applicant in newRoots)
            {
                await ApproveAsync(applicant.ParticipationId);await AssertActiveApprovalAsync(applicant,true);
                var branch=new System.Collections.Generic.List<ParticipantFixture>();
                string code;
                using(AbpSession.Use(1,applicant.UserId))
                    code=(await InUnitOfWorkAsync(()=>Resolve<IProgrammeInvitationAppService>().GetMyInvitationsAsync())).Invitations.Single().Code;
                for(var i=0;i<6;i++)
                {
                    var child=await SeedLeanMemberIdentityAsync(area,"independent-child-"+applicant.CustomerId+"-"+i);
                    using(AbpSession.Use(1,child.UserId))
                    {
                        await InUnitOfWorkAsync(()=>StartLeanAsync(new StartEntryParticipationInput{InviteCode=code}));
                        var id=await UsingDbContextAsync(async c=>await c.EntryParticipations
                            .Where(p=>p.TenantId==1 && p.CustomerId==child.CustomerId).Select(p=>p.Id).SingleAsync());
                        child=child with{ParticipationId=id,SponsorParticipationId=applicant.ParticipationId};
                    }
                    await ConfirmJoiningPaymentAsync(child);
                    LoginAsDefaultTenantAdmin();await ApproveAsync(child.ParticipationId);
                    branch.Add(child);
                }
                await UsingDbContextAsync(async c=>
                {
                    var scope=(await c.AQGreenNetworkPlacements.SingleAsync(p=>p.ParticipantId==applicant.ParticipationId)).PlacementTreeScopeId;
                    var rows=await c.AQGreenNetworkPlacements.Where(p=>p.PlacementTreeScopeId==scope).ToListAsync();
                    rows.Count.ShouldBe(7);rows.Count(p=>p.PlacementParentParticipantId==applicant.ParticipationId).ShouldBe(5);
                    rows.Single(p=>p.ParticipantId==branch[5].ParticipationId).PlacementParentParticipantId.ShouldBe(branch[0].ParticipationId);
                });
            }
            await UsingDbContextAsync(async c=>
            {
                (await c.AQGreenNetworkPlacements.CountAsync(p=>p.TenantId==1)).ShouldBe(21);
                (await c.AQGreenPlacementTreeScopes.CountAsync(s=>s.TenantId==1)).ShouldBe(3);
                (await c.EntryWeeklyCommissions.CountAsync()).ShouldBe(0);
            });
            (await Should.ThrowAsync<Exception>(()=>UsingDbContextAsync(c=>
                c.GetService<IMigrator>().MigrateAsync("20261021051549_AddAQGreenSalesEvidenceInvalidation"))))
                .Message.ShouldContain("AQGREEN_INDEPENDENT_ROOT_HISTORY_PRESENT");
            await UsingDbContextAsync(async c=>
            {
                (await c.AQGreenIndependentRootRequests.CountAsync()).ShouldBe(2);
                // The empty admission extension can roll back. The independent-
                // root migration must still refuse to remove its recorded evidence.
                (await c.Database.GetAppliedMigrationsAsync()).Last().ShouldBe(AQGreenD10BackendSuccessor.IndependentRootMigration);
            });
            await UsingDbContextAsync(c => c.Database.MigrateAsync());
            using (var currentContext = Resolve<AqualLifeStyle.EntityFrameworkCore.AqualLifeStyleDbContext>())
                AqualLifeStyle.EntityFrameworkCore.DatabaseReleasePreflight.Verify(currentContext);
            await UsingDbContextAsync(async c=>
            {
                var intent=await c.AQGreenIndependentRootRequests.FirstAsync();
                foreach(var state in new[]{EntityState.Modified,EntityState.Deleted})
                {
                    c.Entry(intent).State=state;
                    (await Should.ThrowAsync<InvalidOperationException>(()=>c.SaveChangesAsync()))
                        .Message.ShouldBe("AQGreen recruitment attribution evidence is append-only.");
                    c.Entry(intent).State=EntityState.Unchanged;
                }
            });
            await runtime.VerifyStartupAsync();source.Current.FinancialWorkersCommissioned.ShouldBeFalse();
            source.Current.CleanStartEvidence.State.BoundaryUtc.Value.UtcDateTime.ShouldBe(resetBoundary);
            (await Should.ThrowAsync<InvalidOperationException>(()=>runtime.ForTenantAsync(1,false,x.Decision.V2EffectiveAtUtc.AddTicks(-1))))
                .Message.ShouldBe("D10_CLEAN_START_HISTORICAL_FINANCIAL_REPLAY_HELD");
            await UsingDbContextAsync(async c=>
            {
                var old=await c.EntryParticipations.IgnoreQueryFilters().SingleAsync(p=>p.CustomerId==historical.CustomerId && p.TenantId==1);
                old.IsDeleted.ShouldBeTrue();old.JoiningPaymentId.ShouldBe(oldPaymentId);
                (await c.MemberPayments.SingleAsync(p=>p.Id==oldPaymentId)).ExternalReference.ShouldBe("SYNTHETIC-RETIRED-PAYMENT");
                (await c.YocoWebhookReceipts.CountAsync(r=>r.EventId=="SYNTHETIC-RETIRED-EVENT")).ShouldBe(1);
                (await c.AQGreenJoiningCheckouts.SingleAsync(p=>p.ProviderCheckoutId=="SYNTHETIC-RETIRED-CHECKOUT")).PaymentId.ShouldBe(oldPaymentId);
            });
            await VerifyCompanyJoiningThroughD10Async(area, root, children[0]);
             File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("REPRO_MARKER_DIR"),"clean-start-commissioning.ran"),
                 "PostgreSQL: immutable reset and Host-root evidence; pinned schema and restart; independent roots and invitations; real D10 company applicant and destination validation, consent, synthetic checkout/payment/replay, Area approval and five-wide spillover; synthetic provider only.");
            }
            finally { if(businessLease!=null)await businessLease.DisposeAsync(); }
        }

        private async Task VerifyCompanyJoiningThroughD10Async(Guid area, ParticipantFixture root, ParticipantFixture firstChild)
        {
            Resolve<IAQGreenPlacementV2JoiningGate>().ShouldBeOfType<AQGreenD10JoiningGate>();
            LoginAsHostAdmin();
            var outsideArea = await UsingDbContextAsync(async c =>
            {
                var outside = Area.Create(1, "D10OUTSIDE", "Synthetic Area outside D10 scope");
                c.Areas.Add(outside);
                await c.SaveChangesAsync();
                return outside.Id;
            });
            var outsideApplicant = await SeedLeanMemberIdentityAsync(outsideArea, "company-outside-D10");
            var applicant = await SeedLeanMemberIdentityAsync(area, "company-inside-D10");
            var scope = await UsingDbContextAsync(c => c.AQGreenNetworkPlacements.Where(p => p.ParticipantId == root.ParticipationId)
                .Select(p => p.PlacementTreeScopeId).SingleAsync());
            var command = new RegisterAQGreenCompanyAdmissionInput { TenantId = 1, CustomerId = outsideApplicant.CustomerId,
                ScopeId = scope, AcquisitionEvidence = "synthetic D10 company recruitment register" };
            var admin = Resolve<IAdminProgrammeParticipationAppService>();
            (await Should.ThrowAsync<InvalidOperationException>(() => admin.RegisterAQGreenCompanyAdmissionAsync(command)))
                .Message.ShouldBe("D10_AREA_OUTSIDE_AUTHORIZED_SCOPE");
            command.CustomerId = applicant.CustomerId;
            using (AbpSession.Use(1, applicant.UserId))
                await Should.ThrowAsync<Abp.Authorization.AbpAuthorizationException>(() => admin.RegisterAQGreenCompanyAdmissionAsync(command));
            var id = await admin.RegisterAQGreenCompanyAdmissionAsync(command);
            (await admin.RegisterAQGreenCompanyAdmissionAsync(command)).ShouldBe(id);
            applicant = applicant with { ParticipationId = id };
            using (AbpSession.Use(1, applicant.UserId))
            {
                var member = Resolve<IClubMemberProgrammeParticipationAppService>();
                await Should.ThrowAsync<Abp.UI.UserFriendlyException>(() => member.CreateAQGreenJoiningCheckoutAsync(
                    new CreateAQGreenJoiningCheckoutInput { Schedule = AQGreenJoiningPaymentSchedule.Full }));
            }
            await Should.ThrowAsync<AQGreenPlacementConflictException>(() => ApproveAsync(id));

            var checkoutRequest = new CreateAQGreenJoiningCheckoutInput
                { Schedule = AQGreenJoiningPaymentSchedule.Full, AcceptCompanyRegistration = true };
            async Task<ProgrammeCheckoutDto> CheckoutAsync(ParticipantFixture customer)
            {
                using (AbpSession.Use(1, customer.UserId))
                    return await Resolve<IClubMemberProgrammeParticipationAppService>().CreateAQGreenJoiningCheckoutAsync(checkoutRequest);
            }

            await SetCompanyRootAccountActiveAsync(root.CustomerId, false);
            (await Should.ThrowAsync<Abp.UI.UserFriendlyException>(() => CheckoutAsync(applicant)))
                .Message.ShouldBe("The selected AQGreen network is no longer eligible for checkout.");
            await AssertCompanyCheckoutNotCreatedAsync(applicant);
            await SetCompanyRootAccountActiveAsync(root.CustomerId, true);

            await AssertConcurrentCompanyRootDeactivationDeniesCheckoutAsync(root.CustomerId, () => CheckoutAsync(applicant));
            await AssertCompanyCheckoutNotCreatedAsync(applicant);
            await SetCompanyRootAccountActiveAsync(root.CustomerId, true);

            await PaySyntheticAdministratorJoinAsync(applicant, acceptCompany: true);
            await AssertAwaitingApprovalAsync(id);
            LoginAsDefaultTenantAdmin();
            await ApproveAsync(id);
            await ApproveAsync(id);
            await UsingDbContextAsync(async c =>
            {
                var placement = await c.AQGreenNetworkPlacements.SingleAsync(p => p.ParticipantId == id);
                placement.PlacementTreeScopeId.ShouldBe(scope);
                placement.PlacementParentParticipantId.ShouldBe(firstChild.ParticipationId);
                placement.PlacementSlot.ShouldBe(2);
                var attribution = await c.AQGreenRecruitmentAttributions.SingleAsync(a => a.ParticipantId == id);
                attribution.CreditedSponsorParticipantId.ShouldBeNull();
                var consent = await c.AQGreenRecruitmentAttributionConfirmations.SingleAsync(r => r.AttributionId == attribution.Id);
                consent.ConfirmedByUserId.ShouldBe(applicant.UserId);
                (await c.EntryParticipations.SingleAsync(p => p.Id == id)).Status.ShouldBe(EntryParticipationStatus.Active);
                (await c.EntryParticipations.AnyAsync(p => p.CustomerId == outsideApplicant.CustomerId)).ShouldBeFalse();
            });

            LoginAsHostAdmin();
            var late = await SeedLeanMemberIdentityAsync(area, "company-root-ineligible-after-checkout");
            command.CustomerId = late.CustomerId;
            late = late with { ParticipationId = await admin.RegisterAQGreenCompanyAdmissionAsync(command) };
            var existing = await CheckoutAsync(late);
            await SetCompanyRootAccountActiveAsync(root.CustomerId, false);
            var savedCheckout = await UsingDbContextAsync(c => c.AQGreenJoiningCheckouts.SingleAsync(p => p.Id == existing.CheckoutId));
            var paid = await Resolve<ProgrammePaymentConfirmationProcessor>().ProcessAQGreenJoiningCheckoutAsync(savedCheckout.Id,
                "Test", $"synthetic-late-root-{savedCheckout.Id:N}", savedCheckout.ProviderCheckoutId, 1200m, "ZAR", DateTime.UtcNow);
            paid.AwaitingAdministrativeApproval.ShouldBeTrue();
            (await Should.ThrowAsync<Abp.UI.UserFriendlyException>(() => ApproveAsync(late.ParticipationId)))
                .Details.ShouldBe("An eligible AQGreen network was not found.");
            await AssertAwaitingApprovalAsync(late.ParticipationId);
            await UsingDbContextAsync(async c =>
            {
                (await c.MemberPayments.SingleAsync(p => p.Id == paid.PaymentId)).Status.ShouldBe(MemberPaymentStatus.Confirmed);
                (await c.AQGreenJoiningCheckouts.SingleAsync(p => p.Id == savedCheckout.Id)).Status.ShouldBe(HostedPaymentCheckoutStatus.Completed);
                (await c.AQGreenNetworkPlacements.AnyAsync(p => p.ParticipantId == late.ParticipationId)).ShouldBeFalse();
            });
            await SetCompanyRootAccountActiveAsync(root.CustomerId, true);
        }

        private async Task SetCompanyRootAccountActiveAsync(int customerId, bool isActive)
        {
            var admin = Resolve<IAdminCustomerAppService>();
            var customer = await InUnitOfWorkAsync(() => admin.GetAsync(new Abp.Application.Services.Dto.EntityDto<int>(customerId)));
            var result = await admin.UpdateAsync(new AdminUpdateCustomerInput { Id = customerId,
                Email = customer.Email, FirstName = customer.FirstName, LastName = customer.LastName,
                ContactNumber = customer.ContactNumber, HomeAddress = customer.HomeAddress, MembershipId = customer.MembershipId,
                IsActive = isActive, Justification = "Synthetic test of company root eligibility" });
            result.IsActive.ShouldBe(isActive);
        }

        private Task AssertCompanyCheckoutNotCreatedAsync(ParticipantFixture applicant) => UsingDbContextAsync(async c =>
        {
            (await c.AQGreenJoiningCheckouts.AnyAsync(p => p.ParticipationId == applicant.ParticipationId)).ShouldBeFalse();
            (await c.MemberPayments.AnyAsync(p => p.CustomerId == applicant.CustomerId)).ShouldBeFalse();
            var attributionId = await c.AQGreenRecruitmentAttributions.Where(a => a.ParticipantId == applicant.ParticipationId)
                .Select(a => a.Id).SingleAsync();
            (await c.AQGreenRecruitmentAttributionConfirmations.AnyAsync(cn => cn.AttributionId == attributionId)).ShouldBeFalse();
        });

        private async Task AssertConcurrentCompanyRootDeactivationDeniesCheckoutAsync(int rootCustomerId,
            Func<Task<ProgrammeCheckoutDto>> checkout)
        {
            var connectionString = await UsingDbContextAsync(c => Task.FromResult(c.Database.GetConnectionString()));
            await using var writer = new NpgsqlConnection(connectionString);
            await using var observer = new NpgsqlConnection(connectionString);
            await writer.OpenAsync();
            await observer.OpenAsync();
            await using var deactivation = await writer.BeginTransactionAsync();
            // Hold the same customer row that the admin update writes, so that
            // checkout reads an active snapshot but has to wait to lock the root.
            await using var update = new NpgsqlCommand("""
                UPDATE "Customers" SET "IsActive" = FALSE WHERE "TenantId" = 1 AND "Id" = @root
                """, writer, deactivation);
            update.Parameters.AddWithValue("root", rootCustomerId);
            (await update.ExecuteNonQueryAsync()).ShouldBe(1);

            var pending = Task.Run(checkout);
            await using var probe = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database()
                    AND @writer = ANY(pg_blocking_pids(pid)) AND query LIKE '%FOR SHARE OF c, p, a%')
                """, observer);
            probe.Parameters.AddWithValue("writer", writer.ProcessID);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var blocked = false;
            while (!pending.IsCompleted && DateTime.UtcNow < deadline)
            {
                if ((bool)await probe.ExecuteScalarAsync()) { blocked = true; break; }
                await Task.Delay(30);
            }
            await deactivation.CommitAsync();
            blocked.ShouldBeTrue("Checkout must retain a database row lock on the root, so a concurrent deactivation cannot invalidate its snapshot.");
            (await Should.ThrowAsync<Abp.UI.UserFriendlyException>(() => pending.WaitAsync(TimeSpan.FromSeconds(20))))
                .Message.ShouldBe("The selected AQGreen network is no longer eligible for checkout.");
        }

        private async Task<ParticipantFixture> RegisterCleanStartCustomerAsync(Guid area, string label, bool expectEmptyNetwork=true)
        {
            await Resolve<ISettingManager>().ChangeSettingForTenantAsync(1,"Abp.Account.IsSelfRegistrationEnabled","true");
            var name="clean_register_"+Guid.NewGuid().ToString("N");
            using(AbpSession.Use(1,null))
                await InUnitOfWorkAsync(()=>Resolve<IAccountAppService>().Register(new RegisterInput
                {
                    Name="Synthetic",Surname="Post-launch",UserName=name,EmailAddress=name+"@example.test",
                    Password="Synthetic!101",ContactNumber="+27 72 111 2233",HomeAddress="Synthetic fixture address",AreaId=area
                }));
            var identity=await UsingDbContextAsync(async c=>await c.Customers.SingleAsync(p=>p.User.UserName==name));
            await UsingDbContextAsync(async c=>
            {
                (await c.EntryParticipations.AnyAsync(p=>p.CustomerId==identity.Id)).ShouldBeFalse();
                if(expectEmptyNetwork)(await c.AQGreenNetworkPlacements.AnyAsync()).ShouldBeFalse();
                (await c.MemberPayments.AnyAsync(p=>p.CustomerId==identity.Id)).ShouldBeFalse();
                (await c.AQGreenFuneralCoverEntitlements.AnyAsync(p=>p.CustomerId==identity.Id)).ShouldBeFalse();
            });
            using(AbpSession.Use(1,null))
            {
                var manager=Resolve<UserManager>();await manager.InitializeOptionsAsync(1);
                var user=await manager.FindByIdAsync(identity.UserId.ToString());
                user.IsEmailConfirmed.ShouldBeFalse();
                using(AbpSession.Use(null,await UsingDbContextAsync(async c=>await c.Users.Where(u=>u.TenantId==null && u.UserName=="admin").Select(u=>u.Id).SingleAsync())))
                    (await Should.ThrowAsync<InvalidOperationException>(()=>InUnitOfWorkAsync(()=>
                        Resolve<IAQGreenCleanStartRootAppService>().AuthorizeRootAsync(new CleanStartRootInput
                        {TenantId=1,CustomerId=identity.Id,Reason="Synthetic unverified selection rejected"}))))
                        .Message.ShouldBe("D10_CLEAN_START_ROOT_VERIFIED_REGISTRATION_REQUIRED");
                var token=await manager.GenerateEmailConfirmationTokenAsync(user);
                await InUnitOfWorkAsync(()=>Resolve<IAccountAppService>().ConfirmEmail(new ConfirmEmailInput{TenantId=1,UserId=user.Id,Token=token}));
            }
            return new ParticipantFixture(identity.UserId,name,identity.Id,Guid.Empty,null,area,label);
        }

        private async Task AssertAwaitingApprovalOrPaymentAsync(Guid id) => await UsingDbContextAsync(async c=>
        { var p=await c.EntryParticipations.SingleAsync(p=>p.Id==id);p.Status.ShouldNotBe(AqualLifeStyle.Domain.Onyx.EntryParticipationStatus.Active);
            (await c.AQGreenNetworkPlacements.CountAsync()).ShouldBe(0);(await c.MemberPayments.CountAsync(m=>m.CustomerId==p.CustomerId)).ShouldBe(0); });
        private sealed class CleanStartTestSource : IAQGreenD10CommissioningSource
        { public AQGreenD10Commissioning Current;public AQGreenD10Commissioning Read()=>Current; }

        private sealed class SyntheticEmptyReconciliation : IYocoCutoverReconciliationSource
        {
            public bool Reviewed=true;
            private readonly YocoCutoverReconciliation _manifest;
            public SyntheticEmptyReconciliation(long userId) => _manifest=new YocoCutoverReconciliation
            {
                Contract="Aqua.YocoCutover.ReconciliationV1",Authority="OPERATOR_ATTESTED_AUTHORITATIVE_YOCO_RECORDS",
                OperatorUserId=userId,AcceptedAtUtc=DateTimeOffset.UtcNow,ExpiresAtUtc=DateTimeOffset.UtcNow.AddHours(1),
                AquaAcceptanceReference="SYNTHETIC-TEST-ONLY",OwnerAuthorizationReference="SYNTHETIC-TEST-ONLY",
                CapturedEventSetSha256=YocoCutoverService.EventSetHash(Array.Empty<YocoCutoverEvent>()),
                OutstandingReferencesReconciled=true,UnresolvedObligationsRemain=false,Entries=new()
            };
            public (YocoCutoverReconciliation,string) Read()
            {
                _manifest.OutstandingReferencesReconciled=Reviewed;
                return (_manifest,YocoCutoverService.Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(_manifest)));
            }
        }
    }
}
