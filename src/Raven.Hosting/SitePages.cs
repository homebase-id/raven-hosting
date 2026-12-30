using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Raven.Hosting.Components;

namespace Raven.Hosting;

/// <summary>
/// The site around the upgrade page, at ravenhosting.cloud: the landing page with the plans and their
/// prices, sign-in, the terms, the privacy policy and the report form. Anyone can see the plans; choosing one needs signing in
/// (<see cref="UpgradePage"/>). Off, like the upgrade page, while <c>RavenHosting:PublicDomain</c> is empty.
/// </summary>
public static class SitePages
{
    public const string SignIn = "/sign-in";

    /// <summary>The plans and their prices, on the landing page</summary>
    public const string Pricing = "/#plans";

    /// <summary>The plan a new identity starts on, shown first on the landing page as the free one</summary>
    public const string FreePlanId = "free";

    /// <summary>The plan of someone verified, free with a card: verifying gives at least what it gives</summary>
    public const string RegisteredPlanId = "registered";

    /// <summary>
    /// Where "Create a free identity" goes before the browser picks the visitor's region (wwwroot/assets/signup.js):
    /// each region's cluster has its own sign-up host. Never the bare createme.ravenhosting.cloud, the old single one
    /// </summary>
    public const string DefaultSignupUrl = "https://createme.eu.ravenhosting.cloud/";

    // Reports hold a few kilobytes of text; everything else here stays under the service's 4 KB
    private const long ReportBodyLimit = 32 * 1024;

    /// <param name="months">The term chosen with it, chosen on the confirm page too</param>
    public static string SignInFor(string planId, int? months = null) =>
        $"{SignIn}?plan={Uri.EscapeDataString(planId)}{UpgradePage.MonthsQuery(months)}";

    /// <summary>Signing in to the admin pages: back to them afterwards</summary>
    public const string SignInForAdmin = SignIn + "?next=admin";

    /// <summary>Signing in to go on to a page after: /account, verifying with a card, or a join link (<see cref="UpgradePage.NextPath"/>)</summary>
    public static string SignInThen(string next) => $"{SignIn}?next={Uri.EscapeDataString(next)}";

    public static void Map(WebApplication app)
    {
        app.MapGet("/", ShowPlansAsync);

        // Once a page of its own, and still linked to
        app.MapGet("/pricing", (HttpContext context) => Results.Redirect($"/{context.Request.QueryString}#plans"));

        // Whom to sign in; the form goes to the upgrade page, which starts YouAuth. Someone signed in goes on,
        // unless the admin pages want it done again
        app.MapGet(SignIn, async (HttpContext context, string? plan, int? months, string? next, UpgradeOptions options,
            UpgradeSession session, PlanStore planStore) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var chosen = await planStore.GetAsync(plan) is { } p && UpgradePage.IsForSale(p) ? p : null;
            var nextPath = UpgradePage.NextPath(next);
            var signedIn = session.Read(context);
            if (!session.MustSignInFor(next, signedIn))
            {
                return Results.Redirect(nextPath
                    ?? (chosen == null ? UpgradePage.Root : UpgradePage.ConfirmUrl(chosen.Id, months)));
            }

            return UpgradePage.Show<SignInPage>(new
            {
                Plan = nextPath != null ? null : chosen,
                Months = months,
                Next = nextPath != null ? next : null,
                Identity = signedIn?.Identity,
            });
        });

        app.MapGet("/terms-and-conditions", (UpgradeOptions options) =>
            options.Enabled ? UpgradePage.Show<TermsPage>(new { }) : Results.NotFound());

        app.MapGet("/privacy-policy", (UpgradeOptions options) =>
            options.Enabled ? UpgradePage.Show<PrivacyPage>(new { }) : Results.NotFound());

        app.MapGet("/report", (HttpContext context, bool? sent, UpgradeOptions options, IAntiforgery antiforgery) =>
            options.Enabled
                ? UpgradePage.Show<ReportPage>(new { Sent = sent == true, Antiforgery = antiforgery.GetAndStoreTokens(context) })
                : Results.NotFound());

        // Identity hosts link here to report content (Host:ReportContentUrl)
        app.MapGet("/report/content", (UpgradeOptions options) =>
            options.Enabled ? Results.Redirect("/report") : Results.NotFound());

        // A filed report is stored for admins (raven.sh reports); the form is the antiforgery-checked kind
        app.MapPost("/report", async (HttpContext context, IFormCollection form, UpgradeOptions options,
                ReportStore reports, ReportMailer mailer, ReportAlerts alerts, TimeProvider time, IAntiforgery antiforgery,
                ILogger<ReportStore> logger) =>
            {
                if (!options.Enabled)
                {
                    return Results.NotFound();
                }

                // Read by hand, not bound: a field left out is a problem to show, not a bad request
                var report = new ContentReportRequest(form["ContactInfo"], form["ContentType"], form["Violation"],
                    form["ContentAuthor"], form["Evidence"], form["Additional"]);
                var problem = report.Problem();
                if (problem != null)
                {
                    return UpgradePage.Show<ReportPage>(new
                    {
                        Problem = problem,
                        Values = report,
                        Antiforgery = antiforgery.GetAndStoreTokens(context),
                    }, StatusCodes.Status400BadRequest);
                }

                var filedAt = time.GetUtcNow().ToUnixTimeMilliseconds();
                var id = await reports.AddAsync(report, filedAt);
                logger.LogWarning("Content report {id} filed; read it with raven.sh reports", id);
                alerts.Tell(id);

                // The report is kept already, so a mail that fails is logged and the person reporting still sees it sent
                try
                {
                    await mailer.SendAsync(id, filedAt);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Content report {id} filed, but its notice was not mailed", id);
                }
                return Results.Redirect("/report?sent=true");
            })
            .WithMetadata(new RequestSizeLimitAttribute(ReportBodyLimit));
    }

    // The landing page, for anyone. Someone signed in sees their own plan, after the page (plan-now.js); if their
    // host cannot say just now, the page shows without it
    private static async Task<IResult> ShowPlansAsync(HttpContext context, UpgradeOptions options,
        UpgradeSession session, PlanService plans, PlanStore planStore, VerificationService verifications,
        SubscriptionService subscriptions)
    {
        if (!options.Enabled)
        {
            return Results.NotFound();
        }

        var all = await planStore.ListAsync();
        var view = PlansView.Of(all);

        if (session.Read(context) is { } signedIn)
        {
            view = view with { Identity = signedIn.Identity, PlanNowPending = !UpgradePage.WantsPlanNow(context) };
            if (!view.PlanNowPending &&
                await UpgradePage.LocateAsync(context, signedIn, session, plans) is { Error: null } located)
            {
                view = await view.WithNowAsync(all, located, verifications, subscriptions);
            }
        }
        return UpgradePage.Show<LandingPage>(new { View = view });
    }
}

/// <summary>The plans on the landing page and /upgrade</summary>
/// <param name="Free">The plan a new identity starts on, shown first as "free"; null when there is none here</param>
/// <param name="Plans">The plans for sale</param>
/// <param name="Identity">Who is signed in; null for a visitor</param>
/// <param name="PlanNowPending">Whether Now is still to come: plan-now.js asks for it and swaps in what shows it</param>
/// <param name="Now">What the owner has now, as their host says; null for a visitor, or when the host cannot say</param>
/// <param name="CurrentPlan">The owner's plan, for sale or not; null when it is not one of ours, or not known</param>
/// <param name="OfferVerify">Whether they can get a public page by verifying with a card</param>
/// <param name="Verified">How they stand when they are verified; null when they are not</param>
/// <param name="Register">Why to register, when they should be asked to; null when not</param>
/// <param name="Group">Their place on a group plan, their own or someone else's; null when they are on none</param>
/// <param name="EmailOff">Whether an admin turned their email off, so verifying does not give it</param>
public record PlansView(Plan? Free, List<Plan> Plans, string? Identity = null, bool PlanNowPending = false,
    IdentityOnHost? Now = null, Plan? CurrentPlan = null, bool OfferVerify = false,
    VerifiedStatus? Verified = null, RegisterReason? Register = null, GroupPlace? Group = null, bool EmailOff = false)
{
    /// <summary>The name of the owner's plan; its Id when it is not one of ours</summary>
    public string CurrentPlanName => CurrentPlan?.Name ?? Now?.PlanId ?? "none";

    /// <summary>For a visitor</summary>
    /// <param name="all">Every plan, for sale or not</param>
    public static PlansView Of(IReadOnlyCollection<Plan> all) =>
        new(all.FirstOrDefault(p => UpgradePage.SamePlan(p.Id, SitePages.FreePlanId)), all.Where(UpgradePage.IsForSale).ToList());

    /// <summary>With what the host of the one signed in says they have</summary>
    internal async Task<PlansView> WithNowAsync(IReadOnlyCollection<Plan> all, UpgradePage.Located located,
        VerificationService verifications, SubscriptionService subscriptions)
    {
        var current = all.FirstOrDefault(p => UpgradePage.SamePlan(p.Id, located.PlanId));
        var verify = await verifications.StateAsync(Identity!, located.Now);
        var owned = await subscriptions.OwnedByAsync(Identity!);
        var group = await GroupPlace.OfAsync(subscriptions, Identity!, owned);
        var pays = owned is { Subscription.PriceCents: > 0 };
        var emailOff = await verifications.IsEmailOffAsync(Identity!);
        var needsCard = verify is VerifyState.Offered or VerifyState.OfferedMore or VerifyState.SharedPage;
        return this with
        {
            Now = located.Now,
            CurrentPlan = current,
            OfferVerify = verify is VerifyState.Offered or VerifyState.OfferedMore,
            Verified = await verifications.VerifiedAsync(Identity!, located.Now),
            // Someone who can take it: not while buying is closed to them, or once their verification was revoked. Nor someone
            // who pays for a plan, which it would replace, or has a share of someone else's
            Register = (needsCard || verify is VerifyState.HasPage or VerifyState.Verified) && !pays &&
                       group is not { IsLeaving: false }
                ? WhyRegister(located.Now, current, group, verify, needsCard, emailOff,
                    needsCard || await verifications.GivesMoreStorageAsync(Identity!))
                : null,
            Group = group,
            EmailOff = emailOff,
        };
    }

    // The smallest plan that is free with a card and has more room than they have. Someone leaving a group plan is on their
    // way to Free, so for them it is compared with that
    private RegisterReason? WhyRegister(IdentityOnHost? now, Plan? current, GroupPlace? group, VerifyState verify,
        bool needsCard, bool emailOff, bool registeredAdds)
    {
        var leaving = group != null;
        // Verified, they go to Registered by themselves when they leave
        if (now == null || leaving && (Free == null || !needsCard))
        {
            return null;
        }
        var bytes = leaving ? Free!.QuotaBytes : now.PlanQuotaBytes;
        var plan = Plans.Where(p => p.IsFreeWithCard && p.QuotaBytes > bytes && !UpgradePage.SamePlan(p.Id, now.PlanId) &&
                                    PlanFit.Of(p, now).CanChoose && (registeredAdds || !p.IsRegistered))
            .MinBy(p => p.QuotaBytes);
        return plan == null ? null : new RegisterReason(plan, bytes!.Value,
            // Leaving, a page of their own stays (OfferedMore); one shared with the group does not
            AddsPage: plan.PublicWebPresence && (leaving ? verify != VerifyState.OfferedMore && !Free!.PublicWebPresence : now.PublicWebPresence != true),
            AddsEmail: plan.PublicEmail && !emailOff && (leaving ? Free : current)?.PublicEmail != true,
            needsCard, leaving);
    }
}

/// <summary>What registering, the plan that is free with a card, gives someone on top of what they have</summary>
/// <param name="FromBytes">The room they have, or will have on Free when they are leaving a group plan</param>
/// <param name="NeedsCard">Whether their card is checked first: not when they are verified, or have a page already</param>
/// <param name="IsLeaving">Whether they are leaving a group plan, and go to Free</param>
public record RegisterReason(Plan Plan, long FromBytes, bool AddsPage, bool AddsEmail, bool NeedsCard, bool IsLeaving);

/// <summary>
/// Someone's place on a group plan. The one who bought it manages it: they alone change it, pay for it, and name the people
/// on it. Anyone else on it has a share, and buys only a plan of their own, which takes them off this one at once
/// </summary>
/// <param name="Member">Their seat; null for a manager an admin moved to another plan, who manages it all the same</param>
public record GroupPlace(SubscriptionView View, SubscriptionMember? Member)
{
    public string Manager => View.Subscription.Owner;
    public bool IsManager => Member == null || Member.Identity == Manager;

    /// <summary>Whether they are off it, and keep their share only for its grace</summary>
    public bool IsLeaving => !IsManager && Member!.IsLeaving;

    /// <summary>When they lose their share; null when they are not leaving</summary>
    public long? KeepsUntil => IsLeaving ? View.KeepsUntil(Member!) : null;

    /// <summary>Whether they have a share of someone else's plan, and are staying on it</summary>
    public bool IsGuest => !IsManager && !IsLeaving;

    /// <param name="owned">The subscription they pay for, if any</param>
    public static async Task<GroupPlace?> OfAsync(SubscriptionService subscriptions, string identity, SubscriptionView? owned) =>
        owned is { Subscription.IsGroup: true }
            ? new GroupPlace(owned, owned.Holding.FirstOrDefault(m => m.Identity == identity))
            : await subscriptions.CoveringAsync(identity) is { View.Subscription.IsGroup: true } place
            ? new GroupPlace(place.View, place.Member)
            : null;
}
