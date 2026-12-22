# Email OTP

SqlOS Email OTP provides passwordless email-code login and signup across hosted AuthPage, headless UI, and backend SDK usage. For email-link sign-in without a code entry step, see [Magic Link](MAGIC_LINK.md).

## Email provider

Sign-in codes go through any SMTP server, such as Amazon SES or Postmark. To use Azure Communication Services instead, set `AzureCommunicationServicesConnectionString` in place of the `Smtp` settings below. This provisions it:

```bash
AZURE_SUBSCRIPTION_ID=<subscription-id> \
AZURE_RESOURCE_GROUP=<resource-group> \
AZURE_DNS_ZONE_NAME=example.com \
AZURE_DNS_ZONE_RESOURCE_GROUP=<dns-zone-resource-group> \
ACS_EMAIL_DOMAIN=example.com \
ACS_EMAIL_SENDER_USERNAME=no-reply \
ACS_EMAIL_SENDER_DISPLAY_NAME="Example" \
./scripts/azure/setup-acs-email.sh --apply-dns --yes
```

Set runtime configuration:

```bash
SqlOS__EmailOtp__Smtp__Host=<smtp-host>
SqlOS__EmailOtp__Smtp__Username=<smtp-username>
SqlOS__EmailOtp__Smtp__Password=<smtp-password>
SqlOS__EmailOtp__FromAddress=no-reply@example.com
```

```csharp
builder.AddSqlOS<AppDbContext>(options =>
{
    options.AuthServer.ConfigureEmailOtp(email =>
    {
        email.Smtp.Host = builder.Configuration["SqlOS:EmailOtp:Smtp:Host"];
        email.Smtp.Username = builder.Configuration["SqlOS:EmailOtp:Smtp:Username"];
        email.Smtp.Password = builder.Configuration["SqlOS:EmailOtp:Smtp:Password"];
        email.FromAddress = builder.Configuration["SqlOS:EmailOtp:FromAddress"];
        email.ApplicationName = "ChecklistSquad";
    });

    options.AuthServer.SeedAuthPage(page =>
    {
        page.EnabledCredentialTypes = ["email_otp"];
        page.EnablePasswordSignup = false;
    });
});
```

## Hosted AuthPage

Enable `email_otp` in AuthPage settings. Hosted login and signup use the same auth-page renderer and do not issue an auth code until the code is verified.

## Headless UI

Headless browser clients use:

```text
POST /sqlos/auth/headless/email-otp/start
POST /sqlos/auth/headless/email-otp/verify
POST /sqlos/auth/headless/signup/email-otp/start
POST /sqlos/auth/headless/signup/email-otp/verify
POST /sqlos/auth/headless/signup/email-otp/complete
```

Wrong doors are handled without revealing accounts. A signup code for an address that already has an active account signs that account in. A sign-in start for an address with no account sends a sign-up code; a correct code returns `email-otp-signup-complete` with a verified `signupToken`, and `/signup/email-otp/complete` takes the name and creates the account. The direct first-party `/sqlos/auth/email-otp/start` keeps sending nothing to unknown addresses.

The signup flow preserves `customFields`, which lets app-owned UIs pass profile and onboarding context while SqlOS still owns the auth transaction.

The `start` responses include raw one-time tokens that SqlOS intentionally cannot return from a later request reload:

- login OTP: keep `challengeToken` until `/email-otp/verify`
- signup OTP: keep both `signupToken` and `challengeToken` until `/signup/email-otp/verify`

Store these values in component state or browser `sessionStorage`, not in the URL. If the UI route changes from `email-otp` to `email-otp-verify`, do not refetch the headless request in a way that discards those tokens.

## SDK Usage

Existing users:

```csharp
var start = await sqlosAuth.RequestEmailOtpAsync(
    new SqlOSEmailOtpStartRequest("jane@example.com", "web"),
    httpContext);

var login = await sqlosAuth.VerifyEmailOtpAsync(
    new SqlOSEmailOtpVerifyRequest(start.ChallengeToken, code),
    httpContext);
```

New users:

```csharp
var start = await sqlosAuth.RequestEmailOtpSignupAsync(
    new SqlOSEmailOtpSignupStartRequest(
        DisplayName: "Jane Doe",
        Email: "jane@example.com",
        ClientId: "web",
        OrganizationName: "Example Co",
        OrganizationId: null,
        CustomFields: null),
    httpContext);

var login = await sqlosAuth.VerifyEmailOtpSignupAsync(
    new SqlOSEmailOtpSignupVerifyRequest(start.SignupToken, start.ChallengeToken, code),
    httpContext);
```

## Invitations

Email OTP can be used to accept organization invitations. Invite-backed OTP signup creates the user, marks the invited email verified, creates/reactivates membership, consumes the invite, and issues the final session or OAuth redirect only after verification.

See [Email Invitations](INVITATIONS.md).
