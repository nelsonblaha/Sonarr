using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Authentication;
using NzbDrone.Core.Configuration;

namespace Sonarr.Http.Authentication
{
    [AllowAnonymous]
    [ApiController]
    public class AuthenticationController : Controller
    {
        private readonly IAuthenticationService _authService;
        private readonly IConfigFileProvider _configFileProvider;

        public AuthenticationController(IAuthenticationService authService, IConfigFileProvider configFileProvider)
        {
            _authService = authService;
            _configFileProvider = configFileProvider;
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromForm] LoginResource resource, [FromQuery] string returnUrl = null)
        {
            if (_configFileProvider.AuthenticationMethod == AuthenticationType.BlahaSession)
            {
                return Unauthorized();
            }

            var user = _authService.Login(HttpContext.Request, resource.Username, resource.Password);

            if (user == null)
            {
                return Redirect($"~/login?returnUrl={returnUrl}&loginFailed=true");
            }

            var claims = new List<Claim>
            {
                new Claim("user", user.Username),
                new Claim("identifier", user.Identifier.ToString()),
                new Claim("AuthType", AuthenticationType.Forms.ToString())
            };

            var authProperties = new AuthenticationProperties
            {
                IsPersistent = resource.RememberMe == "on"
            };

            await HttpContext.SignInAsync(AuthenticationType.Forms.ToString(), new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies", "user", "identifier")), authProperties);

            if (returnUrl.IsNullOrWhiteSpace() || !Url.IsLocalUrl(returnUrl))
            {
                return Redirect(_configFileProvider.UrlBase + "/");
            }

            if (_configFileProvider.UrlBase.IsNullOrWhiteSpace() || returnUrl.StartsWith(_configFileProvider.UrlBase))
            {
                return Redirect(returnUrl);
            }

            return Redirect(_configFileProvider.UrlBase + returnUrl);
        }

        [HttpPost("logout")]
        public async Task<IActionResult> LogoutHomepage()
        {
            if (_configFileProvider.AuthenticationMethod != AuthenticationType.BlahaSession ||
                Request.Headers["Origin"].ToString() != BlahaSessionHandler.Origin ||
                !string.Equals(Request.Host.Value, "sonarr.blaha.io", System.StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(403);
            }

            if (!await BlahaSessionHandler.Logout(Request.Cookies["admin_token"], HttpContext.RequestAborted))
            {
                return StatusCode(503);
            }

            Response.Cookies.Delete("admin_token", new Microsoft.AspNetCore.Http.CookieOptions { Domain = ".blaha.io", Path = "/", Secure = true, HttpOnly = true });
            return Redirect("https://blaha.io/");
        }

        [HttpGet("logout")]
        public async Task<IActionResult> Logout()
        {
            if (_configFileProvider.AuthenticationMethod == AuthenticationType.BlahaSession)
            {
                Response.Headers["Cache-Control"] = "no-store";
                return Content("<form method='post'><button>Sign out of blaha.io</button></form>", "text/html");
            }

            _authService.Logout(HttpContext);
            await HttpContext.SignOutAsync(AuthenticationType.Forms.ToString());
            return Redirect(_configFileProvider.UrlBase + "/");
        }
    }
}
