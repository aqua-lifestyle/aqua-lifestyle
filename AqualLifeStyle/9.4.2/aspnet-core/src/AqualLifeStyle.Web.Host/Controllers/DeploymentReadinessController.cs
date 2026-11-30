using System.Threading.Tasks;
using Abp.Dependency;
using Abp.Web.Models;
using AqualLifeStyle.Configuration;
using AqualLifeStyle.Web.Host.Health;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AqualLifeStyle.Web.Host.Controllers
{
    [ApiController]
    [DontWrapResult]
    [Route("api/deployment-readiness")]
    [Authorize(AuthenticationSchemes = DeploymentReadinessAuthentication.Scheme,
        Policy = DeploymentReadinessAuthentication.Policy)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class DeploymentReadinessController : ControllerBase, ITransientDependency
    {
        private readonly DeploymentReadinessEvidence evidence;
        private readonly IYocoReceiptReadiness receiptReadiness;
        public DeploymentReadinessController(DeploymentReadinessEvidence evidence, IYocoReceiptReadiness receiptReadiness = null)
        { this.evidence = evidence; this.receiptReadiness = receiptReadiness; }

        [HttpGet]
        public async Task<ActionResult<DeploymentReadinessResponse>> Get([FromQuery] string expectedRevision,
            [FromQuery] string expectedReceiverSha256)
        {
            var response = evidence.Read(expectedRevision);
            if (YocoCutoverOptions.IsM57M60Receiver)
            {
                var readiness = response.Status == "Ready" && receiptReadiness != null && !string.IsNullOrWhiteSpace(expectedReceiverSha256)
                    ? await receiptReadiness.ReadAsync(expectedReceiverSha256) : null;
                if (readiness == null) return StatusCode(503, new DeploymentReadinessResponse { BuildId = response.BuildId });
                return Ok(CreateReceiptReadinessResponse(response.BuildId, readiness));
            }
            return response.Status == "Ready" ? Ok(response) : StatusCode(503, response);
        }

        public static object CreateReceiptReadinessResponse(string buildId, YocoReceiptReadinessResult readiness)
            => new { contract = "aqua.yoco-receipt-readiness", version = 1, status = "Ready",
                buildId, mode = YocoCutoverOptions.M57M60Receiver,
                receiverAssemblySha256 = readiness.AssemblySha256, appliedMigrationCount = readiness.AppliedMigrationCount,
                receiptStore = "ReadVerifiedAndWritable", restrictedOperations = "ReceiptOnly" };
    }
}
