using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security;
using System.IO.Compression;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SqlOS.Database;
using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Security;

namespace SqlOS.AuthServer.Services;

public sealed class SqlOSSamlService
{
    private const string SamlProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private const string SamlAssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string SamlBearerConfirmationMethod = "urn:oasis:names:tc:SAML:2.0:cm:bearer";
    private const string SamlStatePropertyName = "__sqlosSaml";
    internal const string RequestDeniedAuditEvent = "user.login.saml.request_denied";
    // A signed response with a full attribute set is tens of kilobytes. These caps
    // bound the work an unauthenticated ACS post can cause: the encoded length is
    // checked before any lookup or decoding, and the reader stops at the document cap.
    internal const int MaxEncodedSamlResponseLength = 1024 * 1024;
    internal const long MaxSamlDocumentCharacters = 512 * 1024;
    internal const string SamlResponseTooLargeMessage = "SAML response is too large.";
    internal const string SamlResponseMalformedMessage = "SAML response is malformed.";
    private static readonly TimeSpan SamlClockSkew = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> AllowedSignatureMethods = new(StringComparer.Ordinal)
    {
        SignedXml.XmlDsigRSASHA256Url,
        SignedXml.XmlDsigRSASHA384Url,
        SignedXml.XmlDsigRSASHA512Url,
        "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256",
        "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha384",
        "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha512"
    };
    private static readonly HashSet<string> AllowedDigestMethods = new(StringComparer.Ordinal)
    {
        SignedXml.XmlDsigSHA256Url,
        SignedXml.XmlDsigSHA384Url,
        SignedXml.XmlDsigSHA512Url
    };
    private static readonly HashSet<string> AllowedReferenceTransforms = new(StringComparer.Ordinal)
    {
        SignedXml.XmlDsigEnvelopedSignatureTransformUrl,
        SignedXml.XmlDsigC14NTransformUrl,
        SignedXml.XmlDsigExcC14NTransformUrl
    };

    private readonly ISqlOSAuthServerDbContext _context;
    private readonly SqlOSAuthServerOptions _options;
    private readonly SqlOSAdminService _adminService;
    private readonly SqlOSCryptoService _cryptoService;
    private readonly SqlOSAuthorizationServerService? _authorizationServerService;
    private readonly SqlOSMfaPolicyService _mfaPolicyService;

    public SqlOSSamlService(
        ISqlOSAuthServerDbContext context,
        IOptions<SqlOSAuthServerOptions> options,
        SqlOSAdminService adminService,
        SqlOSCryptoService cryptoService,
        SqlOSAuthorizationServerService? authorizationServerService = null,
        SqlOSMfaPolicyService? mfaPolicyService = null)
    {
        _context = context;
        _options = options.Value;
        _adminService = adminService;
        _cryptoService = cryptoService;
        _authorizationServerService = authorizationServerService;
        _mfaPolicyService = mfaPolicyService ?? new SqlOSMfaPolicyService(
            context,
            new SqlOSSettingsService(context, options, SqlOSSmtpAuthEmailSender.BuiltInFor(options)),
            options);
    }

    public async Task<string> CreateAuthorizationUrlAsync(SqlOSAuthorizationUrlRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.State))
        {
            throw new InvalidOperationException("A state value is required.");
        }

        if (string.IsNullOrWhiteSpace(request.CodeChallenge)
            || !string.Equals(request.CodeChallengeMethod, "S256", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML authorization requires an S256 PKCE code challenge.");
        }

        if (!_cryptoService.IsValidS256PkceCodeChallenge(request.CodeChallenge))
        {
            throw new InvalidOperationException(
                "SAML authorization requires a valid RFC 7636 S256 PKCE code challenge.");
        }

        var connection = await _context.Set<SqlOSSsoConnection>()
            .FirstOrDefaultAsync(x => x.Id == request.ConnectionId && x.IsEnabled, cancellationToken)
            ?? throw new InvalidOperationException("SAML connection not found or disabled.");
        var client = await _adminService.RequireClientAsync(request.ClientId, request.RedirectUri, cancellationToken);

        var authorizationRequest = new SqlOSAuthorizationRequest
        {
            Id = _cryptoService.GenerateId("req"),
            ClientApplicationId = client.Id,
            OrganizationId = connection.OrganizationId,
            ConnectionId = connection.Id,
            PresentationMode = "hosted",
            RedirectUri = request.RedirectUri,
            State = request.State,
            Scope = "openid profile email",
            CodeChallenge = request.CodeChallenge,
            CodeChallengeMethod = "S256",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        };
        _context.Set<SqlOSAuthorizationRequest>().Add(authorizationRequest);
        await _context.SaveChangesAsync(cancellationToken);

        return await BuildIdentityProviderRedirectForAuthorizationRequestAsync(
            authorizationRequest.Id,
            cancellationToken);
    }

    public async Task<string> BuildIdentityProviderRedirectForAuthorizationRequestAsync(string authorizationRequestId, CancellationToken cancellationToken = default)
    {
        var authorizationRequest = await _context.Set<SqlOSAuthorizationRequest>()
            .Include(x => x.Connection)
            .FirstOrDefaultAsync(x => x.Id == authorizationRequestId, cancellationToken)
            ?? throw new InvalidOperationException("Authorization request was not found.");

        if (authorizationRequest.CancelledAt != null || authorizationRequest.CompletedAt != null || authorizationRequest.ExpiresAt <= DateTime.UtcNow)
        {
            throw new InvalidOperationException("Authorization request is no longer active.");
        }

        var connection = authorizationRequest.Connection;
        if (connection == null || !connection.IsEnabled)
        {
            throw new InvalidOperationException("SAML connection not found or disabled.");
        }

        // When the bound request demands fresh authentication (max_age=0 or
        // prompt login/select_account), the AuthnRequest carries ForceAuthn so
        // the IdP cannot silently reuse an existing IdP session.
        var samlRequest = BuildAuthnRequest(
            connection,
            forceAuthn: SqlOSAuthorizationServerService.RequiresFreshAuthentication(authorizationRequest));
        authorizationRequest.UiContextJson = StoreSamlRequestState(
            authorizationRequest.UiContextJson,
            new SamlRequestState(samlRequest.Id, samlRequest.AssertionConsumerServiceUrl));
        await _context.SaveChangesAsync(cancellationToken);

        return BuildIdentityProviderRedirectUrl(connection, authorizationRequest.Id, samlRequest.EncodedRequest);
    }

    public async Task<string> HandleAcsAsync(string connectionId, string samlResponse, string relayState, HttpContext? httpContext = null, CancellationToken cancellationToken = default)
    {
        if (samlResponse.Length > MaxEncodedSamlResponseLength)
        {
            throw new InvalidOperationException(SamlResponseTooLargeMessage);
        }

        var connection = await _context.Set<SqlOSSsoConnection>().FirstOrDefaultAsync(x => x.Id == connectionId && x.IsEnabled, cancellationToken)
            ?? throw new InvalidOperationException("SAML connection not found or disabled.");
        var authorizationRequest = await _context.Set<SqlOSAuthorizationRequest>()
            .FirstOrDefaultAsync(x => x.Id == relayState && x.ConnectionId == connectionId, cancellationToken);

        if (authorizationRequest != null)
        {
            if (authorizationRequest.CancelledAt != null || authorizationRequest.CompletedAt != null || authorizationRequest.ExpiresAt <= DateTime.UtcNow)
            {
                throw new InvalidOperationException("Authorization request is no longer active.");
            }

            // A SAML connection only ever signs users into its own organization. A
            // request bound to any other organization is rejected before the assertion
            // is consumed, so nothing is resolved, linked, provisioned, or completed.
            if (!string.IsNullOrWhiteSpace(authorizationRequest.OrganizationId)
                && !string.Equals(authorizationRequest.OrganizationId, connection.OrganizationId, StringComparison.Ordinal))
            {
                await _adminService.RecordAuditAsync(
                    RequestDeniedAuditEvent,
                    "sso_connection",
                    connection.Id,
                    organizationId: connection.OrganizationId,
                    data: new
                    {
                        connectionId = connection.Id,
                        reason = "organization_mismatch",
                        requestOrganizationId = authorizationRequest.OrganizationId
                    },
                    cancellationToken: cancellationToken);
                throw new InvalidOperationException("SAML authorization request is bound to another organization.");
            }

            var samlState = ReadSamlRequestState(authorizationRequest.UiContextJson)
                ?? throw new InvalidOperationException("SAML request state is missing.");
            var assertion = ParseAndValidateAssertion(
                samlResponse,
                connection,
                new SamlValidationContext(samlState.RequestId, samlState.AssertionConsumerServiceUrl, _adminService.GetServiceProviderEntityId()));
            await ConsumeReplayIdentifiersAsync(connection.Id, assertion, cancellationToken);
            return await HandleAuthorizationRequestAcsAsync(
                connection,
                authorizationRequest,
                assertion,
                httpContext,
                cancellationToken);
        }

        throw new InvalidOperationException("SAML authorization request is invalid or expired.");
    }

    private async Task<string> HandleAuthorizationRequestAcsAsync(
        SqlOSSsoConnection connection,
        SqlOSAuthorizationRequest authorizationRequest,
        ValidatedSamlAssertion assertion,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (authorizationRequest.CancelledAt != null || authorizationRequest.CompletedAt != null || authorizationRequest.ExpiresAt <= DateTime.UtcNow)
        {
            throw new InvalidOperationException("Authorization request is no longer active.");
        }

        var principal = assertion.Principal;
        var upstreamMfa = SqlOSUpstreamMfaTrust.EvaluateSaml(
            connection,
            assertion.AuthnContextClassRefs);
        var authenticationMethod = upstreamMfa.Accepted
            ? SqlOSMfaPolicyService.AddAuthenticationMethod(
                "saml",
                SqlOSUpstreamMfaTrust.AuthenticationMethod)
            : "saml";

        var hasAssertedEmail = principal.Attributes.TryGetValue(connection.EmailAttributeName, out var emailValue)
            && !string.IsNullOrWhiteSpace(emailValue);
        // LoginHintEmail is routing input, not an authenticated identity claim.
        // Only a signed assertion attribute can drive first-time email linking
        // or JIT provisioning. Already-bound subjects do not depend on email.
        var email = hasAssertedEmail ? emailValue : null;
        // Resolution, linking, JIT, domain ownership, and completion all run in the
        // connection's organization. HandleAcsAsync has already rejected a request
        // bound to any other organization.
        var organizationId = connection.OrganizationId;
        var user = await ResolveUserAsync(connection, principal, email, hasAssertedEmail, organizationId, cancellationToken)
            ?? throw new InvalidOperationException("No user could be resolved from the SAML assertion.");

        await _adminService.RecordAuditAsync(
            "user.login.saml.assurance",
            "sso_connection",
            connection.Id,
            userId: user.Id,
            organizationId: organizationId,
            data: new
            {
                connectionId = connection.Id,
                assertionIssuer = principal.Issuer,
                upstreamMfa.EvidencePresent,
                upstreamMfa.Accepted,
                upstreamMfa.Reason,
                upstreamMfa.AcceptedClaim,
                upstreamMfa.AcceptedValue,
                upstreamMfa.SamlAuthnContextClassRefs
            },
            cancellationToken: cancellationToken);

        // The assertion's AuthnInstant is when the IdP authenticated the user; the
        // IdP may have silently reused an old IdP session, so ACS processing time
        // overstates freshness. Future-skewed values clamp to now; absent values
        // fall back to now (the assertion consumed in this request is then the
        // best available evidence of authentication).
        var utcNow = DateTime.UtcNow;
        DateTime? assertionAuthTime = assertion.AuthnInstant is { } authnInstant
            ? (authnInstant < utcNow ? authnInstant : utcNow)
            : null;

        if (_authorizationServerService != null)
        {
            authorizationRequest.ResolvedConnectionId = connection.Id;
            authorizationRequest.OrganizationId ??= organizationId;
            var completion = await _authorizationServerService.CompleteCredentialSignInAsync(
                authorizationRequest,
                user,
                authenticationMethod,
                httpContext ?? new DefaultHttpContext(),
                cancellationToken,
                knownAuthenticatedAt: assertionAuthTime);
            return completion.RedirectUrl
                ?? await _authorizationServerService.CreateAuthorizationContinuationRedirectAsync(
                    completion,
                    httpContext ?? new DefaultHttpContext(),
                    cancellationToken);
        }

        var issuanceDecision = await _mfaPolicyService.EvaluateForIssuanceAsync(
            user.Id,
            organizationId,
            authenticationMethod,
            authorizationRequest.Id,
            cancellationToken);
        if (!issuanceDecision.CanIssue)
        {
            throw new InvalidOperationException(SqlOSMfaPolicyService.UnsatisfiedPolicyMessage);
        }

        var client = authorizationRequest.ClientApplication
            ?? await _context.Set<SqlOSClientApplication>()
                .FirstAsync(x => x.Id == authorizationRequest.ClientApplicationId, cancellationToken);
        await _adminService.EnsureApplicationAccessAsync(
            client,
            user.Id,
            organizationId,
            "application.access.authorization_denied",
            httpContext?.Connection.RemoteIpAddress?.ToString(),
            cancellationToken);

        var rawCode = _cryptoService.GenerateOpaqueToken();
        _context.Set<SqlOSAuthorizationCode>().Add(new SqlOSAuthorizationCode
        {
            Id = _cryptoService.GenerateId("acd"),
            AuthorizationRequestId = authorizationRequest.Id,
            UserId = user.Id,
            ClientApplicationId = authorizationRequest.ClientApplicationId,
            OrganizationId = organizationId,
            RedirectUri = authorizationRequest.RedirectUri,
            State = authorizationRequest.State,
            Scope = authorizationRequest.Scope,
            Resource = authorizationRequest.Resource,
            Nonce = authorizationRequest.Nonce,
            AuthTime = assertionAuthTime ?? utcNow,
            CodeHash = _cryptoService.HashToken(rawCode),
            CodeChallenge = authorizationRequest.CodeChallenge,
            CodeChallengeMethod = authorizationRequest.CodeChallengeMethod,
            AuthenticationMethod = authenticationMethod,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });

        authorizationRequest.CompletedAt = DateTime.UtcNow;
        authorizationRequest.ResolvedAuthMethod = authenticationMethod;
        authorizationRequest.ResolvedOrganizationId = organizationId;
        authorizationRequest.ResolvedConnectionId = connection.Id;
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new InvalidOperationException("Authorization request is no longer active.", ex);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new InvalidOperationException("Authorization request is no longer active.", ex);
        }

        await _adminService.RecordAuditAsync(
            "user.login.saml",
            "user",
            user.Id,
            userId: user.Id,
            organizationId: organizationId,
            cancellationToken: cancellationToken);
        var separator = authorizationRequest.RedirectUri.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{authorizationRequest.RedirectUri}{separator}code={Uri.EscapeDataString(rawCode)}&state={Uri.EscapeDataString(authorizationRequest.State)}";
    }

    private SamlAuthnRequest BuildAuthnRequest(SqlOSSsoConnection connection, bool forceAuthn = false)
    {
        var acsUrl = _adminService.GetAssertionConsumerServiceUrl(connection.Id);
        var requestId = $"_{Guid.NewGuid():N}";
        var issueInstant = DateTime.UtcNow.ToString("o");
        var forceAuthnAttribute = forceAuthn ? " ForceAuthn=\"true\"" : string.Empty;

        var xml = $"""
        <samlp:AuthnRequest xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}" ID="{requestId}" Version="2.0" IssueInstant="{issueInstant}" Destination="{connection.SingleSignOnUrl}" AssertionConsumerServiceURL="{acsUrl}"{forceAuthnAttribute}>
          <saml:Issuer>{SecurityElement.Escape(_options.Issuer)}</saml:Issuer>
        </samlp:AuthnRequest>
        """;

        using var output = new MemoryStream();
        using (var deflater = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(xml);
            deflater.Write(bytes, 0, bytes.Length);
        }

        return new SamlAuthnRequest(requestId, acsUrl, Convert.ToBase64String(output.ToArray()));
    }

    private static string BuildIdentityProviderRedirectUrl(SqlOSSsoConnection connection, string relayState, string encodedAuthnRequest)
    {
        var query = $"SAMLRequest={Uri.EscapeDataString(encodedAuthnRequest)}&RelayState={Uri.EscapeDataString(relayState)}";
        var separator = connection.SingleSignOnUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{connection.SingleSignOnUrl}{separator}{query}";
    }

    private ValidatedSamlAssertion ParseAndValidateAssertion(
        string base64Response,
        SqlOSSsoConnection connection,
        SamlValidationContext validationContext)
    {
        XmlDocument xmlDoc;
        try
        {
            var xml = Encoding.UTF8.GetString(Convert.FromBase64String(base64Response));
            xmlDoc = LoadSamlDocument(xml);
        }
        catch (Exception ex) when (ex is FormatException or XmlException)
        {
            throw new InvalidOperationException(SamlResponseMalformedMessage, ex);
        }

        var ns = new XmlNamespaceManager(xmlDoc.NameTable);
        ns.AddNamespace("samlp", SamlProtocolNs);
        ns.AddNamespace("saml", SamlAssertionNs);
        ns.AddNamespace("ds", SignedXml.XmlDsigNamespaceUrl);

        var responseElement = xmlDoc.DocumentElement;
        if (responseElement == null
            || responseElement.LocalName != "Response"
            || responseElement.NamespaceURI != SamlProtocolNs)
        {
            throw new InvalidOperationException("SAML response is invalid.");
        }

        var responseId = RequireSamlIdentifier(responseElement, "response");

        var assertionNodes = responseElement.SelectNodes("saml:Assertion", ns);
        if (assertionNodes == null || assertionNodes.Count != 1 || assertionNodes[0] is not XmlElement assertionElement)
        {
            throw new InvalidOperationException("SAML response must contain exactly one assertion.");
        }
        var assertionId = RequireSamlIdentifier(assertionElement, "assertion");

        var signedElement = ValidateSignature(xmlDoc, connection.X509CertificatePem, ns);
        if (!ReferenceEquals(signedElement, responseElement) && !ReferenceEquals(signedElement, assertionElement))
        {
            throw new InvalidOperationException("SAML signature does not cover the consumed assertion.");
        }

        if (ReferenceEquals(signedElement, responseElement) && !ReferenceEquals(assertionElement.ParentNode, responseElement))
        {
            throw new InvalidOperationException("SAML signature does not cover the consumed assertion.");
        }

        var responseIssuer = responseElement.SelectSingleNode("saml:Issuer", ns)?.InnerText;
        if (!string.IsNullOrWhiteSpace(responseIssuer)
            && !string.Equals(responseIssuer, connection.IdentityProviderEntityId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML response issuer mismatch.");
        }

        var issuer = assertionElement.SelectSingleNode("saml:Issuer", ns)?.InnerText
            ?? throw new InvalidOperationException("SAML assertion issuer missing.");
        if (!string.Equals(issuer, connection.IdentityProviderEntityId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML response issuer mismatch.");
        }

        ValidateResponseCorrelation(responseElement, validationContext);
        var expiresAt = ValidateAssertionConditions(assertionElement, validationContext, ns);

        var nameId = assertionElement.SelectSingleNode("saml:Subject/saml:NameID", ns)?.InnerText
            ?? throw new InvalidOperationException("SAML assertion NameID missing.");

        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attributeNodes = assertionElement.SelectNodes("saml:AttributeStatement/saml:Attribute", ns);
        if (attributeNodes != null)
        {
            foreach (XmlNode attribute in attributeNodes)
            {
                var name = attribute.Attributes?["Name"]?.Value;
                var value = attribute.SelectSingleNode("saml:AttributeValue", ns)?.InnerText;
                if (!string.IsNullOrWhiteSpace(name) && value != null)
                {
                    attributes[name] = value;
                }
            }
        }

        var authnContextClassRefs = assertionElement
            .SelectNodes("saml:AuthnStatement/saml:AuthnContext/saml:AuthnContextClassRef", ns)?
            .OfType<XmlNode>()
            .Select(node => node.InnerText?.Trim())
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!)
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];

        return new ValidatedSamlAssertion(
            new SqlOSSamlPrincipal(issuer, nameId, attributes),
            responseId,
            assertionId,
            expiresAt + SamlClockSkew,
            authnContextClassRefs,
            ExtractAuthnInstant(assertionElement, ns));
    }

    /// <summary>
    /// Extracts the earliest parseable <c>AuthnInstant</c> from the assertion's
    /// AuthnStatements. This is when the IdP says the user actually authenticated;
    /// the IdP may have silently reused an old IdP session, so ACS-processing time
    /// must not be claimed as the authentication moment. Missing or malformed values
    /// yield null and the caller falls back to now.
    /// </summary>
    private static DateTime? ExtractAuthnInstant(XmlElement assertionElement, XmlNamespaceManager ns)
    {
        var statements = assertionElement.SelectNodes("saml:AuthnStatement", ns);
        if (statements == null)
        {
            return null;
        }

        DateTime? earliest = null;
        foreach (var statement in statements.OfType<XmlElement>())
        {
            var parsed = TryParseSamlDateTimeOrNull(statement.GetAttribute("AuthnInstant"));
            if (parsed.HasValue && (earliest == null || parsed.Value < earliest.Value))
            {
                earliest = parsed;
            }
        }

        return earliest;
    }

    private async Task ConsumeReplayIdentifiersAsync(
        string connectionId,
        ValidatedSamlAssertion assertion,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await _context.Set<SqlOSSamlReplay>()
            .Where(x => x.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);

        var replay = new SqlOSSamlReplay
        {
            Id = _cryptoService.GenerateId("srp"),
            ConnectionId = connectionId,
            ResponseId = assertion.ResponseId,
            AssertionId = assertion.AssertionId,
            ConsumedAt = now,
            ExpiresAt = assertion.ReplayExpiresAt
        };
        _context.Set<SqlOSSamlReplay>().Add(replay);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            _context.Set<SqlOSSamlReplay>().Remove(replay);
            throw new InvalidOperationException("SAML response has already been consumed.", ex);
        }
    }

    private static string RequireSamlIdentifier(XmlElement element, string kind)
    {
        var id = element.GetAttribute("ID");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 450)
        {
            throw new InvalidOperationException($"SAML {kind} ID is missing or invalid.");
        }

        return id;
    }

    private static XmlDocument LoadSamlDocument(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxSamlDocumentCharacters
        };
        var xmlDocument = new XmlDocument
        {
            PreserveWhitespace = true,
            XmlResolver = null
        };

        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, settings);
        xmlDocument.Load(reader);
        return xmlDocument;
    }

    private static XmlElement ValidateSignature(XmlDocument xmlDocument, string certificatePem, XmlNamespaceManager ns)
    {
        var signatureNodes = xmlDocument.SelectNodes("/samlp:Response/ds:Signature | /samlp:Response/saml:Assertion/ds:Signature", ns);
        if (signatureNodes == null || signatureNodes.Count != 1 || signatureNodes[0] is not XmlElement signatureElement)
        {
            throw new InvalidOperationException("SAML response signature missing.");
        }

        var signedElement = signatureElement.ParentNode as XmlElement
            ?? throw new InvalidOperationException("Signed SAML element missing.");
        var signedXml = new SignedXmlWithIdResolution(signedElement);
        signedXml.LoadXml(signatureElement);
        ValidateSignedInfo(signedXml);

        var certificate = X509Certificate2.CreateFromPem(certificatePem);
        if (!signedXml.CheckSignature(certificate, true))
        {
            throw new InvalidOperationException("SAML response signature is invalid.");
        }

        var reference = (Reference)signedXml.SignedInfo!.References[0]!;
        var referenceUri = reference.Uri
            ?? throw new InvalidOperationException("SAML signature reference must identify a signed element.");
        var referencedElement = ResolveSignedReference(xmlDocument, referenceUri);
        if (!ReferenceEquals(referencedElement, signedElement))
        {
            throw new InvalidOperationException("SAML signature reference does not match the signed element.");
        }

        return referencedElement;
    }

    private static void ValidateSignedInfo(SignedXml signedXml)
    {
        if (signedXml.SignedInfo == null
            || string.IsNullOrWhiteSpace(signedXml.SignedInfo.SignatureMethod)
            || !AllowedSignatureMethods.Contains(signedXml.SignedInfo.SignatureMethod))
        {
            throw new InvalidOperationException("SAML signature algorithm is not allowed.");
        }

        if (signedXml.SignedInfo.References.Count != 1 || signedXml.SignedInfo.References[0] is not Reference reference)
        {
            throw new InvalidOperationException("SAML signature must contain exactly one reference.");
        }

        if (string.IsNullOrWhiteSpace(reference.Uri) || !reference.Uri.StartsWith("#", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML signature reference must identify a signed element.");
        }

        if (string.IsNullOrWhiteSpace(reference.DigestMethod) || !AllowedDigestMethods.Contains(reference.DigestMethod))
        {
            throw new InvalidOperationException("SAML signature digest algorithm is not allowed.");
        }

        var transforms = new List<Transform>();
        for (var i = 0; i < reference.TransformChain.Count; i++)
        {
            transforms.Add((Transform)reference.TransformChain[i]);
        }
        if (transforms.Count != 2
            || !transforms.Any(t => string.Equals(t.Algorithm, SignedXml.XmlDsigEnvelopedSignatureTransformUrl, StringComparison.Ordinal))
            || !transforms.Any(t => string.Equals(t.Algorithm, SignedXml.XmlDsigC14NTransformUrl, StringComparison.Ordinal)
                || string.Equals(t.Algorithm, SignedXml.XmlDsigExcC14NTransformUrl, StringComparison.Ordinal))
            || transforms.Any(t => string.IsNullOrWhiteSpace(t.Algorithm) || !AllowedReferenceTransforms.Contains(t.Algorithm)))
        {
            throw new InvalidOperationException("SAML signature transform is not allowed.");
        }
    }

    private static XmlElement ResolveSignedReference(XmlDocument document, string uri)
    {
        var id = Uri.UnescapeDataString(uri[1..]);
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidOperationException("SAML signature reference is invalid.");
        }

        XmlElement? match = null;
        foreach (var element in EnumerateElements(document.DocumentElement))
        {
            if (ElementHasId(element, id))
            {
                if (match != null)
                {
                    throw new InvalidOperationException("SAML signature reference ID is ambiguous.");
                }

                match = element;
            }
        }

        return match ?? throw new InvalidOperationException("SAML signature reference target is missing.");
    }

    private static IEnumerable<XmlElement> EnumerateElements(XmlElement? root)
    {
        if (root == null)
        {
            yield break;
        }

        yield return root;
        foreach (XmlNode child in root.ChildNodes)
        {
            if (child is XmlElement childElement)
            {
                foreach (var descendant in EnumerateElements(childElement))
                {
                    yield return descendant;
                }
            }
        }
    }

    private static bool ElementHasId(XmlElement element, string id)
        => string.Equals(element.GetAttribute("ID"), id, StringComparison.Ordinal)
           || string.Equals(element.GetAttribute("Id"), id, StringComparison.Ordinal)
           || string.Equals(element.GetAttribute("id"), id, StringComparison.Ordinal)
           || string.Equals(element.GetAttribute("xml:id"), id, StringComparison.Ordinal);

    private static void ValidateResponseCorrelation(XmlElement responseElement, SamlValidationContext validationContext)
    {
        var responseInResponseTo = responseElement.GetAttribute("InResponseTo");
        if (!string.IsNullOrWhiteSpace(responseInResponseTo)
            && !string.Equals(responseInResponseTo, validationContext.RequestId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML response InResponseTo mismatch.");
        }

        var destination = responseElement.GetAttribute("Destination");
        if (!string.IsNullOrWhiteSpace(destination)
            && !string.Equals(destination, validationContext.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("SAML response destination mismatch.");
        }
    }

    private static DateTime ValidateAssertionConditions(XmlElement assertionElement, SamlValidationContext validationContext, XmlNamespaceManager ns)
    {
        var now = DateTime.UtcNow;
        var conditions = assertionElement.SelectSingleNode("saml:Conditions", ns) as XmlElement
            ?? throw new InvalidOperationException("SAML assertion conditions missing.");

        var notBefore = ParseSamlDateTimeOrNull(conditions.GetAttribute("NotBefore"));
        if (notBefore.HasValue && now + SamlClockSkew < notBefore.Value)
        {
            throw new InvalidOperationException("SAML assertion is not yet valid.");
        }

        var notOnOrAfter = ParseSamlDateTimeOrNull(conditions.GetAttribute("NotOnOrAfter"))
            ?? throw new InvalidOperationException("SAML assertion expiration missing.");
        if (now - SamlClockSkew >= notOnOrAfter)
        {
            throw new InvalidOperationException("SAML assertion has expired.");
        }

        var audiences = conditions.SelectNodes("saml:AudienceRestriction/saml:Audience", ns);
        if (audiences == null
            || audiences.Count == 0
            || !audiences.Cast<XmlNode>().Any(a => string.Equals(a.InnerText, validationContext.Audience, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("SAML assertion audience mismatch.");
        }

        var subjectConfirmationData = assertionElement.SelectNodes(
            "saml:Subject/saml:SubjectConfirmation/saml:SubjectConfirmationData",
            ns);
        if (subjectConfirmationData == null
            || !subjectConfirmationData.Cast<XmlNode>().OfType<XmlElement>().Any(data => IsValidSubjectConfirmation(data, validationContext, now)))
        {
            throw new InvalidOperationException("SAML subject confirmation mismatch.");
        }

        return notOnOrAfter;
    }

    private static bool IsValidSubjectConfirmation(XmlElement subjectConfirmationData, SamlValidationContext validationContext, DateTime now)
    {
        if (subjectConfirmationData.ParentNode is XmlElement confirmation)
        {
            var method = confirmation.GetAttribute("Method");
            if (!string.Equals(method, SamlBearerConfirmationMethod, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!string.Equals(subjectConfirmationData.GetAttribute("Recipient"), validationContext.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(subjectConfirmationData.GetAttribute("InResponseTo"), validationContext.RequestId, StringComparison.Ordinal))
        {
            return false;
        }

        var notOnOrAfter = ParseSamlDateTimeOrNull(subjectConfirmationData.GetAttribute("NotOnOrAfter"));
        return notOnOrAfter.HasValue && now - SamlClockSkew < notOnOrAfter.Value;
    }

    private static DateTime? ParseSamlDateTimeOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return XmlConvert.ToDateTime(value, XmlDateTimeSerializationMode.Utc);
    }

    private static DateTime? TryParseSamlDateTimeOrNull(string? value)
    {
        try
        {
            return ParseSamlDateTimeOrNull(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string StoreSamlRequestState(string? uiContextJson, SamlRequestState state)
    {
        var uiContext = SqlOSHeadlessAuthService.ParseUiContext(uiContextJson) ?? new JsonObject();
        uiContext[SamlStatePropertyName] = JsonSerializer.SerializeToNode(state);
        return uiContext.ToJsonString();
    }

    private static SamlRequestState? ReadSamlRequestState(string? uiContextJson)
    {
        var uiContext = SqlOSHeadlessAuthService.ParseUiContext(uiContextJson);
        if (uiContext == null || !uiContext.TryGetPropertyValue(SamlStatePropertyName, out var value) || value == null)
        {
            return null;
        }

        return value.Deserialize<SamlRequestState>();
    }

    private sealed class SignedXmlWithIdResolution : SignedXml
    {
        public SignedXmlWithIdResolution(XmlElement element) : base(element)
        {
        }

        public override XmlElement? GetIdElement(XmlDocument? document, string idValue)
        {
            if (document?.DocumentElement == null)
            {
                return null;
            }

            return EnumerateElements(document.DocumentElement).FirstOrDefault(element => ElementHasId(element, idValue));
        }
    }

    private async Task<SqlOSUser?> ResolveUserAsync(
        SqlOSSsoConnection connection,
        SqlOSSamlPrincipal principal,
        string? email,
        bool hasAssertedEmail,
        string organizationId,
        CancellationToken cancellationToken)
    {
        var organizationIsActive = await _context.Set<SqlOSOrganization>()
            .AsNoTracking()
            .AnyAsync(x => x.Id == organizationId && x.IsActive, cancellationToken);
        if (!organizationIsActive)
        {
            await RecordFederatedLifecycleDenialAsync(
                SqlOSAuthLifecycleDecision.Denied("organization_inactive"),
                userId: null,
                organizationId: organizationId,
                cancellationToken: cancellationToken);
            return null;
        }

        var bound = await TryResolveBoundSubjectAsync(
            connection.Id,
            principal.Subject,
            organizationId,
            connection.AutoProvisionUsers,
            cancellationToken);
        if (bound.Resolved)
        {
            return bound.User;
        }

        return await ResolveFirstLinkAsync(
            connection,
            principal,
            email,
            hasAssertedEmail,
            organizationId,
            cancellationToken);
    }

    private async Task<(bool Resolved, SqlOSUser? User)> TryResolveBoundSubjectAsync(
        string connectionId,
        string subject,
        string organizationId,
        bool autoProvisionUsers,
        CancellationToken cancellationToken)
    {
        var externalIdentity = await _context.Set<SqlOSExternalIdentity>()
            .FirstOrDefaultAsync(
                x => x.SsoConnectionId == connectionId && x.Subject == subject,
                cancellationToken);
        if (externalIdentity == null)
        {
            return (false, null);
        }

        var user = await _context.Set<SqlOSUser>().FirstAsync(x => x.Id == externalIdentity.UserId, cancellationToken);
        if (!await IsActiveFederatedUserAsync(user.Id, organizationId, cancellationToken))
        {
            return (true, null);
        }

        var membership = await FindMembershipAsync(user.Id, organizationId, cancellationToken);
        if (membership is { IsActive: false })
        {
            await RecordFederatedLifecycleDenialAsync(
                SqlOSAuthLifecycleDecision.Denied("membership_inactive"),
                user.Id,
                organizationId,
                cancellationToken);
            return (true, null);
        }

        if (membership == null)
        {
            if (!autoProvisionUsers)
            {
                return (true, null);
            }

            await EnsureMembershipAsync(organizationId, user.Id, cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
        }

        return (true, user);
    }

    private async Task<SqlOSUser?> ResolveFirstLinkAsync(
        SqlOSSsoConnection connection,
        SqlOSSamlPrincipal principal,
        string? email,
        bool hasAssertedEmail,
        string organizationId,
        CancellationToken cancellationToken)
    {
        if (!hasAssertedEmail || string.IsNullOrWhiteSpace(email))
        {
            await RecordLinkDeniedAsync(connection.Id, organizationId, "email_not_asserted", cancellationToken);
            return null;
        }

        if (!SqlOSEmailAddress.TryCanonicalize(email, out var assertedAddress, out var normalizedEmail))
        {
            await RecordLinkDeniedAsync(connection.Id, organizationId, "invalid_email", cancellationToken);
            return null;
        }

        var existingEmail = await _context.Set<SqlOSUserEmail>()
            .FindByNormalizedEmailAsync(normalizedEmail, email, cancellationToken);
        SqlOSUser? user = null;
        SqlOSUser? pendingUser = null;
        SqlOSUserEmail? pendingEmail = null;
        SqlOSMembership? pendingMembership = null;
        var claim = SqlOSEmailClaimOutcome.NotClaimed;

        if (existingEmail != null)
        {
            if (!await OrganizationOwnsAssertedEmailDomainAsync(organizationId, normalizedEmail, cancellationToken))
            {
                await RecordLinkDeniedAsync(connection.Id, organizationId, "untrusted_email_domain", cancellationToken);
                return null;
            }

            user = await _context.Set<SqlOSUser>().FirstAsync(x => x.Id == existingEmail.UserId, cancellationToken);
            if (!await IsActiveFederatedUserAsync(user.Id, organizationId, cancellationToken))
            {
                return null;
            }

            var membership = await FindMembershipAsync(user.Id, organizationId, cancellationToken);
            if (membership is { IsActive: false })
            {
                await RecordFederatedLifecycleDenialAsync(
                    SqlOSAuthLifecycleDecision.Denied("membership_inactive"),
                    user.Id,
                    organizationId,
                    cancellationToken);
                return null;
            }

            if (membership == null && !connection.AutoProvisionUsers)
            {
                await RecordLinkDeniedAsync(connection.Id, organizationId, "auto_provision_disabled", cancellationToken);
                return null;
            }

            var existingBinding = await _context.Set<SqlOSExternalIdentity>()
                .FirstOrDefaultAsync(
                    x => x.SsoConnectionId == connection.Id && x.UserId == user.Id,
                    cancellationToken);
            if (existingBinding != null)
            {
                await RecordLinkDeniedAsync(connection.Id, organizationId, "connection_already_linked", cancellationToken);
                return null;
            }

            // The assertion from an organization that owns the email's domain proves the mailbox.
            // Linking to an address nobody has proven yet goes through the claim, which evicts
            // everything attached before it; a verified address is linked as-is.
            claim = await SqlOSEmailOwnershipClaim.ClaimAsync(
                _context,
                existingEmail,
                "saml",
                SqlOSEmailClaimPresentation.None,
                DateTime.UtcNow,
                cancellationToken);
            if (membership == null)
            {
                pendingMembership = await EnsureMembershipAsync(organizationId, user.Id, cancellationToken);
            }
        }
        else if (connection.AutoProvisionUsers)
        {
            // Just-in-time provisioning creates a verified global email, so the tenant's IdP may
            // only create addresses inside domains the organization has proven it owns.
            if (!await SqlOSOrganizationEmailDomains.IsAtVerifiedDomainAsync(_context, organizationId, normalizedEmail, cancellationToken))
            {
                await RecordLinkDeniedAsync(connection.Id, organizationId, SqlOSOrganizationEmailDomains.UntrustedDomainReason, cancellationToken);
                return null;
            }

            var displayName = $"{principal.Attributes.GetValueOrDefault(connection.FirstNameAttributeName, string.Empty)} {principal.Attributes.GetValueOrDefault(connection.LastNameAttributeName, string.Empty)}".Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = assertedAddress;
            }

            pendingUser = new SqlOSUser
            {
                Id = _cryptoService.GenerateId("usr"),
                DisplayName = displayName,
                DefaultEmail = assertedAddress,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            pendingEmail = new SqlOSUserEmail
            {
                Id = _cryptoService.GenerateId("eml"),
                UserId = pendingUser.Id,
                Email = assertedAddress,
                NormalizedEmail = normalizedEmail,
                IsPrimary = true,
                IsVerified = true,
                VerifiedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow
            };
            _context.Set<SqlOSUser>().Add(pendingUser);
            _context.Set<SqlOSUserEmail>().Add(pendingEmail);
            pendingMembership = await EnsureMembershipAsync(organizationId, pendingUser.Id, cancellationToken);
            user = pendingUser;
        }
        else
        {
            await RecordLinkDeniedAsync(connection.Id, organizationId, "auto_provision_disabled", cancellationToken);
            return null;
        }

        if (user == null)
        {
            return null;
        }

        var pendingIdentity = new SqlOSExternalIdentity
        {
            Id = _cryptoService.GenerateId("ext"),
            UserId = user.Id,
            SsoConnectionId = connection.Id,
            Issuer = principal.Issuer,
            Subject = principal.Subject,
            Email = email,
            CreatedAt = DateTime.UtcNow
        };
        _context.Set<SqlOSExternalIdentity>().Add(pendingIdentity);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return user;
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            claim.Revert(_context);
            DetachAdded(pendingIdentity);
            DetachAdded(pendingUser);
            DetachAdded(pendingEmail);
            DetachAdded(pendingMembership);

            var recovered = await TryResolveBoundSubjectAsync(
                connection.Id,
                principal.Subject,
                organizationId,
                connection.AutoProvisionUsers,
                cancellationToken);
            if (recovered.Resolved)
            {
                return recovered.User;
            }

            await RecordLinkDeniedAsync(connection.Id, organizationId, "concurrent_binding_conflict", cancellationToken);
            return null;
        }
    }

    private async Task RecordLinkDeniedAsync(
        string connectionId,
        string organizationId,
        string reason,
        CancellationToken cancellationToken)
    {
        await _adminService.RecordAuditAsync(
            "user.login.saml.link_denied",
            "sso_connection",
            connectionId,
            organizationId: organizationId,
            data: new
            {
                connectionId,
                reason
            },
            cancellationToken: cancellationToken);
    }

    private async Task<bool> OrganizationOwnsAssertedEmailDomainAsync(
        string organizationId,
        string normalizedEmail,
        CancellationToken cancellationToken)
    {
        if (await SqlOSOrganizationEmailDomains.IsAtVerifiedDomainAsync(_context, organizationId, normalizedEmail, cancellationToken))
        {
            return true;
        }

        // Existing-email linking still honors the operator-set PrimaryDomain until #410 retires it
        // as a trust input. The comparison uses canonical ASCII domains in code, never collation.
        var primaryDomain = await _context.Set<SqlOSOrganization>()
            .AsNoTracking()
            .Where(x => x.Id == organizationId)
            .Select(x => x.PrimaryDomain)
            .FirstOrDefaultAsync(cancellationToken);
        return SqlOSOrganizationEmailDomains.SameDomain(primaryDomain, SqlOSEmailAddress.GetDomain(normalizedEmail));
    }

    private void DetachAdded(object? entity)
    {
        if (entity == null || _context is not DbContext dbContext)
        {
            return;
        }

        var entry = dbContext.Entry(entity);
        if (entry.State == EntityState.Added)
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task<SqlOSMembership?> FindMembershipAsync(
        string userId,
        string organizationId,
        CancellationToken cancellationToken)
        => await _context.Set<SqlOSMembership>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId && x.OrganizationId == organizationId, cancellationToken);

    private async Task<bool> IsActiveFederatedUserAsync(
        string userId,
        string organizationId,
        CancellationToken cancellationToken)
    {
        var lifecycle = await SqlOSAuthLifecyclePolicy.EvaluateAsync(
            _context,
            userId,
            organizationId: null,
            cancellationToken: cancellationToken);
        if (lifecycle.IsActive)
        {
            return true;
        }

        await RecordFederatedLifecycleDenialAsync(lifecycle, userId, organizationId, cancellationToken);
        return false;
    }

    private async Task RecordFederatedLifecycleDenialAsync(
        SqlOSAuthLifecycleDecision lifecycle,
        string? userId,
        string organizationId,
        CancellationToken cancellationToken)
    {
        await SqlOSAuthLifecyclePolicy.RevokeForDenialAsync(
            _context,
            userId,
            organizationId,
            lifecycle,
            DateTime.UtcNow,
            cancellationToken);
        SqlOSAuthLifecyclePolicy.AddDeniedAudit(
            _context,
            _cryptoService.GenerateId("aud"),
            "saml_callback",
            lifecycle,
            userId,
            organizationId);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<SqlOSMembership?> EnsureMembershipAsync(
        string organizationId,
        string userId,
        CancellationToken cancellationToken)
    {
        var existing = await _context.Set<SqlOSMembership>()
            .FirstOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == userId, cancellationToken);
        if (existing != null)
        {
            if (!existing.IsActive)
            {
                throw new InvalidOperationException("No user could be resolved from the SAML assertion.");
            }

            return null;
        }

        var membership = new SqlOSMembership
        {
            OrganizationId = organizationId,
            UserId = userId,
            Role = "member",
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        };
        _context.Set<SqlOSMembership>().Add(membership);
        return membership;
    }

    private sealed record SamlAuthnRequest(string Id, string AssertionConsumerServiceUrl, string EncodedRequest);
    private sealed record SamlRequestState(string RequestId, string AssertionConsumerServiceUrl);
    private sealed record SamlValidationContext(string RequestId, string AssertionConsumerServiceUrl, string Audience);
    private sealed record SqlOSSamlPrincipal(string Issuer, string Subject, Dictionary<string, string> Attributes);
    private sealed record ValidatedSamlAssertion(
        SqlOSSamlPrincipal Principal,
        string ResponseId,
        string AssertionId,
        DateTime ReplayExpiresAt,
        IReadOnlyList<string> AuthnContextClassRefs,
        DateTime? AuthnInstant);

    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
        => SqlOSDatabaseErrors.IsUniqueConstraintViolation(exception);
}
