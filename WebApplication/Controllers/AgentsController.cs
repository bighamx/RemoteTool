using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace RemoteTool.WebApi.Controllers;

[Authorize]
[Route("agents")]
public sealed class AgentsController : Controller
{
    [HttpGet("codex")]
    public IActionResult Codex() { ViewBag.Agent = "codex"; ViewBag.Title = "Codex"; return View("Index"); }

    [HttpGet("codex/usage")]
    public IActionResult CodexUsage() { ViewBag.Title = "Codex 用量规划"; return View("CodexUsage"); }

    [HttpGet("claude")]
    public IActionResult Claude() { ViewBag.Agent = "claude"; ViewBag.Title = "Claude Code"; return View("Index"); }

    [HttpGet("hermes")]
    public IActionResult Hermes() { ViewBag.Agent = "hermes"; ViewBag.Title = "Hermes"; return View("Index"); }
}
