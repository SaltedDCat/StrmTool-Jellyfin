using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace StrmTool;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("StrmTool/PatchStatus")]
public sealed class PatchStatusController : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult<PatchStatus> Get() => StrmExternalFilesPatch.Status;
}

public sealed record PatchStatus(string SubtitleStatus, string AudioStatus, string HarmonyVersion);
