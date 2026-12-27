using System.Security.Claims;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// The long claim types ASP.NET Core's token handlers rename a token's claims to by default
    /// (<c>tid</c> becomes <c>http://schemas.microsoft.com/identity/claims/tenantid</c>). A claim
    /// looked up only by its short name would be missed on such a principal, and with it the
    /// caller's tenant or roles.
    ///
    /// <para>A copy of <c>JsonWebTokenHandler.DefaultInboundClaimTypeMap</c>, because the library that
    /// has it comes with BifrostQL.Oidc and principals from an app's own token handler are read here
    /// too. A test compares the copy with the original.</para>
    /// </summary>
    internal static class InboundClaimNames
    {
        internal static readonly IReadOnlyDictionary<string, string> LongNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["actort"] = ClaimTypes.Actor,
            ["birthdate"] = ClaimTypes.DateOfBirth,
            ["email"] = ClaimTypes.Email,
            ["family_name"] = ClaimTypes.Surname,
            ["gender"] = ClaimTypes.Gender,
            ["given_name"] = ClaimTypes.GivenName,
            ["nameid"] = ClaimTypes.NameIdentifier,
            ["sub"] = ClaimTypes.NameIdentifier,
            ["website"] = ClaimTypes.Webpage,
            ["unique_name"] = ClaimTypes.Name,
            ["oid"] = "http://schemas.microsoft.com/identity/claims/objectidentifier",
            ["scp"] = "http://schemas.microsoft.com/identity/claims/scope",
            ["tid"] = "http://schemas.microsoft.com/identity/claims/tenantid",
            ["acr"] = "http://schemas.microsoft.com/claims/authnclassreference",
            ["adfs1email"] = "http://schemas.xmlsoap.org/claims/EmailAddress",
            ["adfs1upn"] = "http://schemas.xmlsoap.org/claims/UPN",
            ["amr"] = "http://schemas.microsoft.com/claims/authnmethodsreferences",
            ["authmethod"] = ClaimTypes.AuthenticationMethod,
            ["certapppolicy"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/applicationpolicy",
            ["certauthoritykeyidentifier"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/authoritykeyidentifier",
            ["certbasicconstraints"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/basicconstraints",
            ["certeku"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/eku",
            ["certissuer"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuer",
            ["certissuername"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/issuername",
            ["certkeyusage"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/keyusage",
            ["certnotafter"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/notafter",
            ["certnotbefore"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/notbefore",
            ["certpolicy"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatepolicy",
            ["certpublickey"] = ClaimTypes.Rsa,
            ["certrawdata"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/rawdata",
            ["certserialnumber"] = ClaimTypes.SerialNumber,
            ["certsignaturealgorithm"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/signaturealgorithm",
            ["certsubject"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/subject",
            ["certsubjectaltname"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/san",
            ["certsubjectkeyidentifier"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/subjectkeyidentifier",
            ["certsubjectname"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/subjectname",
            ["certtemplateinformation"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplateinformation",
            ["certtemplatename"] = "http://schemas.microsoft.com/2012/12/certificatecontext/extension/certificatetemplatename",
            ["certthumbprint"] = ClaimTypes.Thumbprint,
            ["certx509version"] = "http://schemas.microsoft.com/2012/12/certificatecontext/field/x509version",
            ["clientapplication"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-application",
            ["clientip"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-ip",
            ["clientuseragent"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-client-user-agent",
            ["commonname"] = "http://schemas.xmlsoap.org/claims/CommonName",
            ["denyonlyprimarygroupsid"] = ClaimTypes.DenyOnlyPrimaryGroupSid,
            ["denyonlyprimarysid"] = ClaimTypes.DenyOnlyPrimarySid,
            ["denyonlysid"] = ClaimTypes.DenyOnlySid,
            ["devicedispname"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/displayname",
            ["deviceid"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/identifier",
            ["deviceismanaged"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/ismanaged",
            ["deviceostype"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/ostype",
            ["deviceosver"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/osversion",
            ["deviceowner"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/userowner",
            ["deviceregid"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/registrationid",
            ["endpointpath"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-endpoint-absolute-path",
            ["forwardedclientip"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-forwarded-client-ip",
            ["group"] = "http://schemas.xmlsoap.org/claims/Group",
            ["groupsid"] = ClaimTypes.GroupSid,
            ["idp"] = "http://schemas.microsoft.com/identity/claims/identityprovider",
            ["insidecorporatenetwork"] = "http://schemas.microsoft.com/ws/2012/01/insidecorporatenetwork",
            ["isregistereduser"] = "http://schemas.microsoft.com/2012/01/devicecontext/claims/isregistereduser",
            ["ppid"] = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/privatepersonalidentifier",
            ["primarygroupsid"] = ClaimTypes.PrimaryGroupSid,
            ["primarysid"] = ClaimTypes.PrimarySid,
            ["proxy"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/x-ms-proxy",
            ["pwdchgurl"] = "http://schemas.microsoft.com/ws/2012/01/passwordchangeurl",
            ["pwdexpdays"] = "http://schemas.microsoft.com/ws/2012/01/passwordexpirationdays",
            ["pwdexptime"] = "http://schemas.microsoft.com/ws/2012/01/passwordexpirationtime",
            ["relyingpartytrustid"] = "http://schemas.microsoft.com/2012/01/requestcontext/claims/relyingpartytrustid",
            ["role"] = ClaimTypes.Role,
            ["roles"] = ClaimTypes.Role,
            ["upn"] = ClaimTypes.Upn,
            ["winaccountname"] = ClaimTypes.WindowsAccountName,
        };

        /// <summary><paramref name="claimType"/>, and the type the handlers rename it to when there is one.</summary>
        public static string[] WithLongName(string claimType)
            => LongNames.TryGetValue(claimType, out var mapped) ? [claimType, mapped] : [claimType];
    }
}
