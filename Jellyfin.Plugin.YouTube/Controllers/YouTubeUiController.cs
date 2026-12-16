using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.YouTube.Controllers;

/// <summary>
/// Serves modular repo-template jellyfin-ui assets for YouTube plugin configuration pages.
/// </summary>
[ApiController]
[Route("YouTube/ui")]
public class YouTubeUiController : ControllerBase
{
    [HttpGet("{asset}")]
    [AllowAnonymous]
    public ActionResult GetUiAsset(string asset)
    {
        var contentType = asset switch
        {
            "faserf-tokens.css" => "text/css; charset=utf-8",
            "faserf-jellyfin-ui.css" => "text/css; charset=utf-8",
            "jellyfin-ui.js" => "application/javascript; charset=utf-8",
            _ => null
        };
        if (contentType == null)
        {
            return NotFound();
        }

        var resName = $"{typeof(Plugin).Namespace}.Configuration.ui.{asset}";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName);
        if (stream == null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), contentType);
    }
}
