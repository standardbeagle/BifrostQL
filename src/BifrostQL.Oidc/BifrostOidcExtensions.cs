using BifrostQL.Server.Auth;

// The namespace of the options classes, which an app that calls this imports already.
namespace BifrostQL.Server;

/// <summary>Adds provider login and bearer tokens to a BifrostQL server.</summary>
public static class BifrostOidcExtensions
{
    /// <summary>
    /// Lets the <c>JwtSettings</c> section register the OpenID Connect login (<c>ClientId</c>) and
    /// bearer-token validation (<c>Bearer</c>). Without this call an app with either setting does not
    /// start. It registers nothing by itself: the settings decide.
    /// </summary>
    public static BifrostSetupOptions AddOidc(this BifrostSetupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.SignIn = new OidcSignInPackage();
        return options;
    }

    /// <summary>
    /// Lets the shared <c>JwtSettings</c> section register the OpenID Connect login and bearer-token
    /// validation for every endpoint with auth on, as on the options of <c>AddBifrostQL</c>.
    /// </summary>
    public static BifrostMultiDbOptions AddOidc(this BifrostMultiDbOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.SignIn = new OidcSignInPackage();
        return options;
    }
}
