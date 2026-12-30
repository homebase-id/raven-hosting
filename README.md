# raven-hosting

Raven Hosting's service for Homebase identities: invitation codes for signups, the hosting plans, plan grants,
the upgrade page where owners get a bigger plan, and the site around it at https://ravenhosting.cloud (the plans
and their prices, the terms, the privacy policy and the report form).

The identity hosts (odin-core) call it at signup to check a code and take a use; a host that says who is signing
up has them kept on the use too, for the Channels pages. The hosts have no plans of their own (odin-core #1994):
this service holds them, and sends what a plan gives whenever it gives one. Admins manage codes and plans with
`raven.sh` or curl.

## Run it

```bash
dotnet run --project src/Raven.Hosting     # http://localhost:5246, Development config
dotnet test

./build-docker-image.sh && ./run-attached.sh              # the image, on 127.0.0.1:5246, database in ./data
```

## Command line

`./raven.sh` wraps the API. `./raven.sh setup` saves both keys to `~/.raven-hosting` (outside the
repo, readable only by you); then for plans `plans` (a table; `--json` for the service's answer), `plan-create`,
`plan-edit`, `plan-price`, `plan-delete`; for codes `./raven.sh create --uses 5 --source "spring campaign" --plan registered --owner frodo.demo.rocks`,
`list`, `stats`, `edit`, `disable`, `enable`, `validate`, `use`, `undo`; and for grants `grant --id frodo.demo.rocks --plan veterans`, `grants`, `retry`. `./raven.sh help` explains each command and its arguments.

## Tests

`dotnet test` runs the store tests, every API endpoint over HTTP in process, and `raven.sh` with bash against
the service on a real port. The script tests need `jq`: without it they are skipped locally and fail under CI.
`.github/workflows/test.yml` builds and runs them on every pull request and push to main.

## Deploy

`.github/workflows/build-and-deploy.yml` (run by hand) builds, tests and pushes
`ghcr.io/homebase-id/raven-hosting-internal:<branch>`, then asks the ansible controller to deploy it
(`deploy raven-hosting aux raven-hosting-internal <tag>`) to blackbird-aux, behind Caddy at
https://ravenhosting.cloud (the site and the APIs), the same way homebase-social-sync deploys. The controller only deploys what the
DevOps repo allowlists (`odin-deploy.sh`, `run-playbook.sh`), so that has to be set up first.

The container listens on 8080 and keeps its database in `/data`: mount a volume there.

## A code

| Field | |
|---|---|
| `code` | 12 Crockford base32 characters, shown as `K7QX-M2PD-9FHW`; input is case-insensitive and ignores dashes and spaces |
| `owner` | the identity the code belongs to; optional |
| `source` | free text: where the code came from |
| `enablePublicWebPresence` | **deprecated**: whether an identity that signs up with it gets a public home page, on identity hosts from before odin-core #1974. Later hosts ignore it and take it from the identity's plan. Optional, on by default; still stored and sent for those older hosts |
| `planId` | the hosting plan, and so the quota and public home page, an identity that signs up with it gets; required when a code is made, and can be changed but not removed. It must be one of the [plans](#plans); the code keeps the plan's own Id, whatever case it was given in. `null` only on codes made before it was required, which leave the plan to the identity host |
| `maxUses`, `usesLeft` | how many signups it allows, and how many are left |
| `disabled` | a disabled code cannot be used, whatever uses it has left |

## API (`/api/v1/invitation-codes`, key in the `Odin-Api-Key` header)

| Call | Key | Answer |
|---|---|---|
| `POST /validate {code}` | signup | `{valid}`: exists and has a use left |
| `POST /use {code, identity?}` | signup | `{used, code}`: takes a use, atomically, and returns the code with what its plan gives now, `code.quotaBytes`, `code.publicWebPresence`, `code.emailEnabled` and `code.emailAliasLimit`, which the host stores on the new identity. They are `null` for a code whose plan is not here (made before plans were), and the host uses its defaults; the service logs a warning. A host that says who is signing up (`identity`) starts their [subscription](#subscriptions) here: a free one of the code's plan, with no end, set on the host by the grant worker once the identity is there. odin-core does not send it yet |
| `POST /undo-use {code}` | signup | 204: gives the latest use back |
| `POST / {owner?, maxUses, source, planId, enablePublicWebPresence?}` | create | the new code |
| `GET /?owner=<odinId>` | create | the codes, all of them without `owner` |
| `GET /stats?sinceDays=<n>` | create | codes and signups in total, by source, by owner, by plan (`name: null` for old codes without one) and by week (Monday, UTC). `sinceDays` limits only the signups counted; the code counts (`neverUsed`, `usedUp`, `disabled`, codes, uses allowed, `usesLeft`) are always about every code as it is now. `usesLeft` on each line is the signups its codes still allow, disabled codes counting none: watch `byPlan[].usesLeft` to see when a plan needs more codes |
| `PATCH /<code> {maxUses?, source?, owner?, enablePublicWebPresence?, planId?, disabled?}` | create | the code as it is now; 404 if there is none. Fields left out stay as they are; `"owner": ""` removes the owner |

Bad input (owner not a domain, a missing `planId` or one that is not a plan, `maxUses` outside 1..10000) is a 400.
Creating a code:

```bash
curl -X POST https://<service>/api/v1/invitation-codes/ \
  -H 'Odin-Api-Key: <create key>' -H 'Content-Type: application/json' \
  -d '{"owner":"frodo.demo.rocks","maxUses":5,"source":"spring campaign","planId":"registered"}'
```

## Plans

A plan is what an identity gets. The identity hosts store each identity's `planId`, `quotaBytes`,
`publicWebPresence` and, from odin-core #2427, `emailEnabled` and `emailAliasLimit` on its registration, and enforce the
quota and public home page; they do not know what a plan Id means. This service keeps the plans, and sends all of them
whenever it gives an identity a plan: with a code at signup, and with every grant.

| Field | |
|---|---|
| `id` | letters, digits, `.`, `_` and `-`, up to 64; unique whatever its case, and found in any case. Cannot be changed. `grants`, `admin` and `account` are reserved |
| `name`, `description` | what owners see; the name is required |
| `quotaBytes` | bytes an identity on it may store; more than 0, there is no unlimited. `storage` in answers is the same, as people read it (`1 TB`) |
| `publicWebPresence` | whether an identity on it has a public home page |
| `publicEmail` | whether an identity on it may have a public email address; `false` by default. The hosts are sent it as `emailEnabled` |
| `emailAliases` | how many email aliases an identity on it may have, 0 or more; `0` by default. The hosts are sent it as `emailAliasLimit` |
| `seats` | how many identities it covers, 1 to 50; `1` by default. More than 1 makes it a **group plan**: its `quotaBytes` is a pool the one who pays shares out between the people on it, at least 1 GB each, so it must be at least 1 GB per seat ([Subscriptions](#subscriptions)) |
| `forSale` | whether owners can buy it on the upgrade page; `false` by default. A plan for sale has at least one price |
| `prices` | what it costs, one price per billing term, shortest first: `{months, amountCents}` in US cents, `months` from 1 to 120 (1 monthly, 12 yearly, 24 two-yearly...), `amountCents` 0 or more (0 is free). Answers add `amount` (`$50`), `per` (`year`) and `text` (`$50 / year`). Nothing charges them yet: the upgrade page's checkout is a test |
| `recommended` | whether its card is marked "Recommended" for visitors; `false` by default. When more than one is, the first listed is. Someone signed in whose host says their quota is recommended the next size up instead: the smallest plan for sale with more room than they have, or none when no plan has more |
| `sortOrder` | plans are listed by this, then by `id`; `0` by default. The home page and `/upgrade` show them smallest first |
| `createdAt`, `updatedAt` | unix ms |

Each plan is kept as one row: its `id`, and a JSON document with everything else, prices included. A new field is
a new property in the document rather than a new column, and a document from before a field existed reads it as
its default. The first plans table, a column per field, is moved into documents the first time the service starts.

Editing a plan changes nothing for identities already on it: a grant keeps what the plan gave when it was made,
and an identity that signed up with a code keeps what it got then. The change applies to the next signup or
purchase. A plan cannot be deleted while a code or a grant uses it; to retire one, mark it not for sale. `free`
and `registered` cannot be deleted. `registered` is what [verifying](#verified-identities) gives, so it cannot be priced above $0
either, or, once it is for one person at $0, be taken off sale or made a group plan.

### API (`/api/v1/plans`, create key)

| Call | Answer |
|---|---|
| `POST / {id, name, quotaBytes, publicWebPresence, publicEmail?, emailAliases?, seats?, forSale?, description?, prices?: [{months, amountCents}], sortOrder?, recommended?}` | the new plan; 409 if the Id is taken |
| `GET /` | every plan, by `sortOrder`, then `id` |
| `GET /<id>` | the plan; 404 if there is none |
| `PATCH /<id> {name?, description?, quotaBytes?, publicWebPresence?, publicEmail?, emailAliases?, seats?, forSale?, sortOrder?, recommended?}` | the plan as it is now; 404 if there is none. Fields left out stay as they are. `forSale: true` on a plan with no price is a 400 |
| `PUT /<id>/prices/<months> {amountCents}` | the plan, with that term added or its price changed; 404 if there is no such plan |
| `DELETE /<id>/prices/<months>` | the plan, without that term; 404 if it has none; 409 for the last price of a plan for sale |
| `DELETE /<id>` | 204; 404 if there is none; 409 while a code or grant uses it |

Bad input (a bad or reserved Id, no name, a quota of 0 or less, a missing `quotaBytes` or `publicWebPresence`,
`emailAliases` below 0, `seats` outside 1..50 or with less than 1 GB each, a price for 0 or more than 120 months or
below 0, two prices for one term, a plan for sale with no price) is a 400.

Changing a plan or a price changes nothing for subscriptions already bought: each keeps the seats, storage, term and
price it was bought at, and renews at that price.

### Who may buy (`/api/v1/purchases`, create key)

Until real card processing is in, buying on the upgrade page is locked. Everyone can see the plans, sign in and
confirm a plan, but only **testers** can check out; anyone else sees **Coming soon** in place of the checkout button,
and a checkout they reach anyway (`GET` or `POST /upgrade/checkout`) is a 403 "Coming soon" page. A new service
starts closed, with no testers. Admin grants are not affected. `raven.sh purchases` shows and changes it.

| Call | Answer |
|---|---|
| `GET /` | `{open, testers: [{identity, addedAt}]}` |
| `PUT /open {open}` | the same, after opening (`true`: anyone signed in may buy) or closing (`false`: only testers) |
| `PUT /testers/<identity>` | the same, with the identity added; adding one already there changes nothing. 400 for a name that is not a domain |
| `DELETE /testers/<identity>` | the same, without it; 404 if it is not a tester |

### Deploying plans

There are no built-in plans. After deploying, and before anyone signs up, create them: until then every code's
`use` carries its plan Id alone, and new identities get the host's default quota (60 GB) whatever their code's
plan. The starting set, today's plans:

| Id | Quota | Public page | For sale |
|---|---|---|---|
| `free` | 64424509440 (60 GB) | yes | no |
| `free-1gb` | 1073741824 (1 GB) | no | no |
| `free-5gb` | 5368709120 (5 GB) | no | no |
| `registered` | 10737418240 (10 GB) | yes | yes |
| `veterans` | 1099511627776 (1 TB) | yes | yes |
| `tiny-test` | 1048576 (1 MB) | no | no |

```bash
./raven.sh plan-create --id free --name Free --quota-bytes 64424509440 --public-web-presence true
./raven.sh plan-create --id free-1gb --name "Free 1 GB" --quota-bytes 1073741824 --public-web-presence false
./raven.sh plan-create --id free-5gb --name "Free 5 GB" --quota-bytes 5368709120 --public-web-presence false
./raven.sh plan-create --id tiny-test --name "Tiny test" --quota-bytes 1048576 --public-web-presence false

# The plans for sale need their prices: --price <months>:<dollars>, once per term
./raven.sh plan-create --id registered --name Registered --quota-bytes 10737418240 --public-web-presence true \
  --price 12:0 --for-sale true --sort-order 1   # what verifying gives, so at $0
./raven.sh plan-create --id veterans --name Veterans --quota-bytes 1099511627776 --public-web-presence true \
  --price 1:<dollars> --price 12:<dollars> --price 24:<dollars> --for-sale true --sort-order 2
./raven.sh plans
./raven.sh stats      # every plan under "by plan" should be one of the plans above
```

A code whose plan is not one of the plans still works, with the host's defaults; give it a plan with
`./raven.sh edit <code> --plan <plan id>`.

## Subscriptions

Each identity's plan is its latest [grant](#plan-grants); the grants before it are its history. A plan someone pays
for is a **subscription**, tracked here rather than by a payment provider (`SubscriptionStore`, `SubscriptionService`):

| Table | One row per | |
|---|---|---|
| `subscriptions` | plan someone pays for | the **owner** (who pays and manages it), the plan with its `seats` and storage (`pool_bytes`) and the term and price as bought, `auto_renew`, the term paid for now (`period_start`, `period_end`), `status` (`active`, then `ended`) |
| `subscription_members` | identity it names | `invited`, `active`, `declined`, `removed`, `left` or `ended`; its share of the pool (`quota_bytes`); its join link's token while invited; when it left, and when it stopped holding a seat (`dropped_at`) |
| `invoices` | term | the term and amount, `open`, `paid` (when, how: `test-checkout`, `admin:<identity>`, `migration`, later a provider; a reference) or `void` |

What each member gets is still a grant, now carrying the subscription's Id (`subscription_id`): grants are what the
hosts are told. Where an identity's plan came from:

| Grant source | | Until |
|---|---|---|
| `code` | signed up with an invitation code (when the host says who, on `/use`) | no end |
| `signup` | signed up without a code: the free plan (Id `free`), with what it offers then | no end |
| `admin` | an admin changed its plan; it comes off any subscription it was on | no end |
| `purchase` | the owner, on a subscription they pay for | its term, then its grace |
| `group` | a member of someone else's subscription, who joined it | its term, then its grace; or leaving's grace |
| `expiry` | the service, after a subscription ran out or a member's grace after leaving was over | no end |

- **Buying** (the upgrade page's test checkout, for now) makes a subscription the buyer owns, with its first invoice
  paid. Someone owns one at a time: buying again changes its plan and term, paid from then. Nothing paid for is lost:
  what was left of the old term, by its value (price × time left ÷ term), is added to the new term as extra time at
  the new plan's rate (`SubscriptionService.CarryOver`); checkout shows it, and the plan's history notes it. It is
  refused while it names more people than the new plan has seats, or their shares add up to more than
  its storage. On a plan for one, the buyer takes the seat and the whole quota.
- **Group plans.** The owner always takes a seat: they cannot leave their own plan (to stop, they turn auto-renew
  off), nor join someone else's group plan while theirs runs. They name each person by identity on `/account`; each gets a
  join link (`/join/<token>`, 32 random bytes, working 14 days, and only signed in as the identity named, so it is
  kept to show the owner again, not hashed) and joins after signing in with YouAuth. A share is held from the
  invitation; by default an equal part, in whole GB, of what is unassigned between the seats left. Shares are at
  least 1 GB (`SubscriptionStore.MinimumShareBytes`) and add up to no more than the pool; **Split evenly** divides it
  between everyone but those leaving. A changed share is set on the member's host as a new grant.
- **One plan at a time.** An identity is an active member of one subscription at most (a unique index). Joining
  another leaves the one it was on at once; on a plan for one it owns, auto-renew is turned off.
- **Leaving.** A member removed by the owner, or who leaves, keeps the plan, and its seat and share stay held, for
  **14 days' grace** (`PlanService.Grace`); then it goes to the `free` plan. A cancelled or declined invitation frees
  its seat at once.
- **Renewing.** With auto-renew on, an `open` invoice for the next term is made 7 days before the term runs out
  (`SubscriptionService.InvoiceAhead`), at the price bought. Paid (by an admin's **Mark paid**, or the owner's test
  checkout on `/account`), the term moves on; paid in the grace, the new term still starts when the old one ran out.
  Turning auto-renew off voids an open invoice.
- **Running out.** Unpaid, or with auto-renew off, a subscription keeps going for 14 days' grace after its term. Then,
  hourly (`RavenHosting:ExpiryIntervalMinutes`, 60), it ends and every member still on it is granted the `free` plan
  (an `expiry` grant, noting why), unless an admin gave them another plan meanwhile. Nothing is deleted: an identity
  storing more than the free plan allows is over quota, and its host refuses new files until it upgrades. Admins can
  **extend** one by months (from when it runs out, or from now if that passed), which voids an open invoice.
- **Add-ons** (`plan_add_ons`) are on top of the plan, whatever plan the identity is on, given by admins: more
  storage, a public home page on or off (off is a safety tool), a public email address and more email aliases.
  Each can end on a date (removed hourly once it passed). The host is given the plan's quota (a member's share, on a group plan) plus every storage add-on, the plan's email aliases
  plus every alias add-on, and the latest public home page and public email add-ons in place of the plan's
  (`Entitlement`); a change is set on the host straight away
  (`PlanService.ReapplyAsync`), and the daily reconcile compares the host with plan plus add-ons. The upgrade page
  compares plans without storage add-ons, which stay.
- **History:** every grant keeps `note` (why), `madeBy` (the admin, on the admin pages), and `reappliedAt` (when it
  was last set on the host again: an add-on changed, or the host drifted); add-ons keep who added and removed them.
- **Before subscriptions**, a purchase was a grant with its price and end (`price_months`, `price_amount_cents`,
  `ends_at`). The first time the service starts, each identity whose latest grant was one becomes the owner and only
  member of a subscription for the rest of that term, with auto-renew off and one invoice paid by `migration`;
  earlier purchases keep their price in their note; then those columns are dropped.

## Plan grants

The service also gives identities plans: a **grant** says identity X is owed plan P, and the service sets it on
the identity host that serves X, with what P gives: its quota, public web presence, email and aliases, as they were when
the grant was made (or, on a group plan, the member's share of the quota). P must be one of the [plans](#plans) (400 otherwise). Admins make
grants (`./raven.sh grant`); [subscriptions](#subscriptions) make `purchase`, `group` and `expiry` grants. A plan is
set only through a grant, never by a link.

### Finding the host

The service knows the identity hosts by their provisioning domains (`RavenHosting__IdentityHosts`), and calls only those,
with the one plan key they all take (`RavenHosting__AccountServiceApiKey`; odin-core's `Registry__AccountService__ApiKey`). To find
the host that serves X it asks, in order: the host the request named (`host`, only if it is a known one; owner
consoles send it as `?host=` in the upgrade link), the host that last had X, then every other known host. The
first to answer `200` has it; `404` means not there. The host API (odin-core, on the provisioning domain):

| Call | Answer |
|---|---|
| `GET /api/plans/v1/identities/<identity>` | `{domain, planId, quotaBytes, publicWebPresence, emailEnabled, emailAliasLimit}`, the quota being the one in effect; 404 if the host does not serve it |
| `PUT /api/plans/v1/identities/<identity>/plan {planId, quotaBytes, publicWebPresence, emailEnabled, emailAliasLimit, reference}` | the same, after setting them; values left out stay as they are. 400 for an empty plan Id or a quota that is not more than 0; 404 as above. Setting what it already has changes nothing |

A grant made before plans were kept here has no quota or public web presence, and sends `planId` and `reference`
alone: the host keeps the identity's own. Grants made before the email values were kept get them from their plan when
the service starts, once; one whose plan is gone stays without, and does not send them.

### Statuses

| Status | |
|---|---|
| `pending` | not set yet: no host has the identity, a host is down, or it answered something else. Tried again after 1, 2, 4... minutes, at most every 6 hours, for as long as it takes: a paid plan is never given up on |
| `applied` | the host has it; `host` says which, `appliedAt` when |
| `failed` | the host refused the plan (`400`: an empty plan Id or a quota that is not more than 0, which this service never sends). Not retried by itself; once the cause is fixed, `retry` |
| `superseded` | a newer grant for the same identity was made before the host had this one: never set, so it cannot land over the newer plan or share |

A background task tries due grants every minute (`RavenHosting__GrantRetryIntervalSeconds`) and, ten
minutes after starting and then once a day (`RavenHosting__ReconcileIntervalHours`), reconciles: for each identity it asks the host for the plan Id, quota,
public web presence, email and alias limit it has, and if any differs from its latest applied grant, sets the grant again. Only what both
sides have is compared: a grant from before plans were kept here by its plan Id alone, and a host from before
odin-core #1994, which does not say its quota or public web presence, not on those, nor one from before
odin-core #2427 on email and aliases. So a plan changed by hand on
a host with `odin-admin tenant set-plan` is undone within a day for an identity that has a grant; give such an
identity a new grant instead.

### API (`/api/v1/plans/grants`, create key)

| Call | Answer |
|---|---|
| `POST / {identity, planId, source?, reference?, host?}` | the grant, with the plan's `quotaBytes` and `publicWebPresence` now, after trying to set it straight away; a plan with no end. A `planId` that is not a plan is a 400. Paid plans are [subscriptions](#subscriptions), not made here. `source` is `admin` (the default) or another of the grant sources; `reference` is the caller's id for it, e.g. a payment id, made up when left out. The same `reference` again is the same grant (not set twice); for another identity or plan it is a 409 |
| `GET /?identity=<odinId>&status=<status>` | the grants, newest first; both filters optional |
| `POST /<id>/retry` | tries a pending or failed grant again now; 404 if there is none, 409 if it is already applied |

```bash
curl -X POST https://<service>/api/v1/plans/grants/ \
  -H 'Odin-Api-Key: <create key>' -H 'Content-Type: application/json' \
  -d '{"identity":"frodo.demo.rocks","planId":"veterans","source":"admin"}'
```

## Site

The public pages, in `SitePages.cs`, on the same Razor components and stylesheet as the upgrade page:

- **`/`**: what hosting costs, and the only page with the prices for a visitor. First Free (Id `free`,
  `SitePages.FreePlanId`), with **Create a free identity**, beside the plans for sale at $0 (free with a card); then the
  paid ones, either personal or family (`?for=family` opens on those, and so does managing one), with a monthly or yearly choice that goes along to
  the confirm page (`months`). Choosing one asks a visitor to sign in. Someone signed in has started already, so instead of the free plans they
  see what they have now, and, when they have less than the plan that is free with a card, why to register for it
  (`RegisterOffer`; not while buying is closed to them, their verification is revoked, they pay for a plan, or they have a
  share of someone else's, unless they are leaving it); then the paid plans, their own marked. `/upgrade` shows the same (`PlanSections`). If their host cannot be asked just then, the page shows
  without it. Each group has its own recommended plan: the first marked so, or for an owner the next size up in their own
  group. Someone on a family plan is told whether they manage it (they bought it) or who does (`GroupPlace`); one who does
  not is recommended nothing, and the confirm page says that buying a plan of their own takes them off the family's. **Pricing** in every header goes to the plans here (`/#plans`), and so do `/pricing`, once a page of its own, and
  `/upgrade` for a visitor.
- **`/sign-in?plan=<id>`**: a box for the identity, sent to `/upgrade?id=<identity>&plan=<id>`, which signs them in
  (below) and then goes straight to confirming that plan. The plan, and the term chosen with it
  (`months`), ride along in a short cookie on `/upgrade`, as they do when verifying with a card comes first.
- **`/account`** ("Your plan" in the header, for someone signed in; `/sign-in?next=account` and back otherwise): their
  plan as their host says; invitations waiting for them; the subscription they pay for, with its price, when it
  renews or ends, **auto-renew** on or off, **Change plan**, and the people on it with their shares, join links,
  **New link**, **Remove** and **Cancel invitation**, **Save shares**, **Split evenly**, **Add someone**; or the plan
  someone else pays for that they are on, with **Leave this plan**. What needs doing on Billing (a renewal with no
  card, a declined charge, an invoice due, no email) is a line here linking there. ([Subscriptions](#subscriptions)
  has the rules.)
- **`/account/billing`** ("Billing" in the header; `/sign-in?next=billing` and back): the saved card (**Replace it**,
  **Remove**, **Add a card**), every invoice (an open one paid with the saved card, a new card, or the test checkout
  for those who may buy), and the name, address and email on the invoices. Card, invoice and billing actions come
  back here.
- **`/join/<token>`**: a join link. Not signed in, it signs them in (`/sign-in?next=join/<token>`) and comes back.
  Signed in as the identity named, it shows whose plan, their share, what it gives, and what happens to the plan
  they are on now, with **Join** and **Decline**; signed in as anyone else, or once used, replaced, expired or ended,
  it says why not.
- **`/terms-and-conditions`**, **`/privacy-policy`**: as they were on the old Netlify site (ravenhosting-web); the
  privacy policy also says what the [traffic](#traffic) counts keep.
- **`/report`**: the report form for content that breaks the terms; `/report/content`, where identity hosts link
  (`Host:ReportContentUrl`), redirects to it. Reports are kept in the database (`content_reports`) and read with
  `./raven.sh reports` (`GET /api/v1/reports?sinceDays=<n>`, create key) or on the admin pages' `/admin/reports`,
  where one can also be deleted for good.
  New ones raise the [alert](#alerts) `abuse_report`, in the log and the chat group, and each is mailed as a bare notice, if
  [report mail](#report-mail) is set up.

**Create a free identity** goes to the visitor's region's sign-up host: the page carries the EU host and
`wwwroot/assets/signup.js` picks by time zone, then language, in step with odin-js `detectRegion`. Every header
has **Sign in**, or the identity signed in and **Sign out**, which goes back to `/` and ends its sign-ins in every
browser (`sign_outs`: a cookie from before it is refused).

### Report mail

When a report is filed, the service mails a bare notice through SMTP2GO's HTTPS API (`POST /email/send`, the key
in the `X-Smtp2go-Api-Key` header), the way odin-core sends its own mail: `Report #<id> filed on <domain>`, the
time in UTC and the link to `/admin/reports`. Never what the person reporting wrote: their contact details and
evidence stay in the database. The report is stored first, so a mail that fails is logged (`its notice was not
mailed`) and the form still says it was sent; it is not retried. Off without `RavenHosting__ReportMail__ApiKey`
and a recipient (see [Configuration](#configuration)); the startup log says which.

## Payments

Cards are taken through Mollie, and the card never reaches this service. Every card form (checkout, verifying, Your
plan) is Mollie's card form (`card-component`, Mollie.js v2: [guide](https://docs.mollie.com/docs/custom-checkout-components)),
in frames from `js.mollie.com`, which takes the card and shows the bank's confirmation (3-D Secure) on our page
(`wwwroot/assets/checkout-embedded.js`, `CardForm`). The page asks this service for a Mollie checkout session
(`POST /upgrade/checkout/session`, `/account/verify/session`, `/account/card/session`), and opens the form with its
token. The service (`PaymentService`, `MollieClient`):

1. makes the buyer a Mollie customer, once per identity (`mollie_customers`);
2. makes the session for a **first** payment by card on that customer, which saves the card for renewals. Mollie
   makes the payment itself, and the session does not say which: the service finds it by the Id here in the
   payment's `metadata`, from the webhook or among the customer's payments, and checks its buyer and amount. Loading
   the page again goes on with the session that is open;
3. hears it is paid, from whichever comes first: the buyer's return to `/upgrade/paid`, Mollie's webhook
   (`POST /payments/mollie-webhook`, which carries only the payment's Id, so its status is asked of Mollie), or the
   worker, which asks after open payments every round. Paid, it buys the plan, `PaidBy` `mollie` and the `tr_` Id as
   the reference, once. Declined, the buyer is back at the checkout to try again.

If Mollie refuses the session or its form cannot load, the page says so ("We couldn't load the card form"); there is
no other card form. Not yet known: whether accounts may use it live, and whether its first payments save the card in
USD. Mollie says its test mode is limited: there every card shows as Mastercard (its docs say so), and the expiry
shown has not matched the one entered.

**What went wrong is in the log:**

- why Mollie says a card did not work (`insufficient_funds (...)`), with Mollie's payment and checkout session;
- that the card form did not load, or was sent, as the page tells (`POST /upgrade/card-form-event`), never with anything of
  the card. Mollie's form shows its own errors in its own frame, and tells the page none of them;
- `got nowhere`: the form was sent, but two minutes later Mollie had made no payment at all. Usually the Mollie account
  or its form is the cause: look the session up with Mollie. The chat group is told too (`payment_stuck`), once for
  each payment and once an hour for each identity. One sent again after a payment on the same session failed is not noticed.

**Admins see it** on **Payments** (`/admin/payments`), under Recent attempts: every purchase, renewal, card saved and $0 card
check of the last 7, 30 or 90 days, how it came out and why not, with Mollie's Ids; all, those that failed, or those that got
nowhere. Overview counts the failed ones of the last 7 days, and an identity's Billing tab lists its card checks.

Renewals: once an invoice is due, the worker charges it to the saved card (a **recurring** payment), up to 3 times,
a day apart; owners can also pay an open invoice on Billing (`/account/billing`), which charges the saved card the same way, or pay it
with a new card (`/account/invoices/<id>/card`: a first payment, which saves that card for the renewals after). Never
paid, the subscription runs out through its grace as before.

### Saved cards

An owner's saved card is the newest valid card mandate on their customer in `mollie_customers` (`SavedCards`). Mollie
keeps the card; Mollie's mandate gives only the brand, last four digits and expiry, shown as "Visa ending 4242,
expires 08/2028". One that has expired, or was made with the other key (test or live), is not offered.

- **Saved** by buying a plan or paying an invoice with a new card (above), by ticking **Save this card for later** when
  verifying (the check's customer then becomes the owner's), or by **Add a card** on Your plan. Only the newest is
  kept: the cards before it are taken off. The checkout says, under the card form, that a new card is kept for
  renewals, by Mollie (PCI DSS Level 1), with only a reference here.
- **Add a card** (`/account/card`, also **Replace it**): Mollie's card form, a $0 first payment on the owner's
  customer (kind `card` in `card_payments`, charging nothing), confirmed with their bank; back at
  `/account/card/back`, once it is paid or authorized, the card is the saved card.
- **The checkout** offers it first: **Pay $5 with Visa ending 4242** makes a recurring payment on it, with no card form
  and no bank page (`useSaved` on `POST /upgrade/checkout`). A bank that wants to confirm declines it, and the owner
  pays with the card form below it instead. A second click within 5 minutes goes on with the first charge.
- **Billing** (`/account/billing`) shows it, with **Remove** (`POST /account/card/remove`), which takes every card off
  their customer at Mollie. Renewals then have no card to charge. With auto-renew on, Your plan warns when there is no
  saved card, when it expires before the renewal, or when the renewal's charge was declined, linking to Billing to fix
  it. Nothing is mailed yet, even to owners who gave an email.
- **Admins** see it on the identity's page (`/admin/subscriptions/<identity>`), asked of Mollie with the page (5 seconds at
  most): the card, how it was saved, the owner's Mollie customer (linked to Mollie's dashboard), and **Remove saved
  card** (`POST /admin/subscriptions/<identity>/card/remove`), which does the same as the owner's.
- **Noted** in `saved_cards` (`PaymentStore`) whenever Mollie is asked or a card is saved or removed: the card as last
  heard, and how it was saved. The admin lists read this, not Mollie: a **Card** ✓ on Subscriptions, and on Renewals a
  Card column and **Won't renew** (auto-renew on, but no saved card, one that expires before the renewal, or a
  declined charge; also in the CSV, `saved_card` and `wont_renew`). A card taken off in Mollie's dashboard shows
  until the owner's card is next asked of Mollie.

### Invoices

Every invoice an owner has had, ended plans' too, is listed on **Billing** (`/account/billing`), each linking to
`/account/invoices/<id>`: a page of its own (`InvoicePage`, `wwwroot/assets/invoice.css`) laid out as an invoice, with
**Print or save as PDF**, which opens the browser's print window (the page prints without the site around it). It shows
the number (`RH-` and the Id, six digits), dates, who issued it, who it is for, the plan and period, the amount in USD,
and how it was paid (by card, with Mollie's payment Id). Void invoices are not shown. Admins open the same page from the
identity's Invoices (`/admin/subscriptions/<identity>/invoices/<id>`).

- **Who issues it**: Raven Hosting, ravenhosting.cloud, written into the page.
- **Who it is for**: the identity, and the name, company, address, country, VAT or tax number and email the owner may
  fill in on Billing (`billing_details`, `POST /account/billing`). Their details as they are now are printed on every
  invoice, older ones too.
- **Email**: required to buy a paid plan. A paid checkout with none saved asks for it first (`POST
  /upgrade/checkout/email`; the buy routes also take `email`), and an owner of a running paid plan can't save Billing
  with it left out. Owners who already pay and have none are asked on Your plan and Billing; renewals go on without
  it. Nothing is sent to it yet.

### Kept payments

Each payment is kept in `card_payments`. One paid but not applied (the plan changed meanwhile, so its members no
longer fit) is logged as an error and keeps its `problem`: refund it in Mollie's dashboard.

Off without `RavenHosting__Mollie__ApiKey` and `__ProfileId`, and the checkout is the test one; the startup log says
which. A `test_` key puts the card form in test mode, where only the test cards in Mollie's docs work
(any future expiry and CVC). Mollie can only reach the webhook on the public domain; elsewhere (development) the
worker and the return page settle payments without it. Prices are charged in USD, so the Mollie profile must have
cards enabled for USD. Who may buy (`/api/v1/purchases`) still applies.

## Verified identities

What verifying does, in short:

| When | What happens |
|---|---|
| Someone verifies | Email and a public web page turn on. They get the bigger storage and the higher number of email aliases of their plan and Registered. |
| They were on Free | They move to Registered. |
| They were on any other plan | They stay on it. |
| They are on a family plan | They keep just their share of its storage. Email, the web page and the aliases turn on as for anyone. |
| Their paid plan ends | They go to Registered, not Free. |
| An admin revokes or resets them | They lose what verifying gave them. If verifying had put them on Registered, they go back to Free. |
| An admin turned off their email or web page | It stays off, even if they verify. |

The details:

An owner can have a public home page and email by verifying with a card, which keeps spammers out
(`VerificationService`, `/account/verify`). Only with Mollie on, and only for those who may buy (`/api/v1/purchases`).

- **The check** is a $0 first payment by card, in either of Mollie's card forms, on a Mollie customer of its own. Paid
  (or authorized), the customer is deleted, and the saved card with it, so it can never be charged; unless they ticked
  **Save this card for later**, when it becomes their [saved card](#saved-cards). With Mollie's new card form the box is
  sent as it changes (`POST /account/verify/keep`), as Mollie's own button sends nothing of the page's. A check is given up
  on after two hours. An identity gets 10 tries a day, and a card verifies at most 3 identities, told apart by Mollie's
  card fingerprint.
- **Registered** (the plan with the Id `registered`, while it is for one person at $0) is what verifying gives; it is not
  bought, and has no confirm page: **Register for free** on the plans, and choosing it, are the same card check, and leave
  even a paid plan as it is. (It could be bought at $0 before: revoking ends such a subscription.)
- **Another plan at $0**, or the $0 term of one, is only given once they are verified, or have a public page
  of their own (`VerifyState.SharedPage`: one from someone else's group plan does not count): they are sent to verify first, then back to the plan. A cookie on `/account` keeps the plan for the two hours a check may
  take; **Not now**, or coming to verify for a public page, forgets it.
  Such a plan renews by itself, with no saved card, unless their verification was revoked. The last page tells them to pick a theme.
- **Buying a plan** with a card verifies the buyer too; the card limit does not apply. The test checkout, plans an
  admin gives, and the other people on a group plan do not count.
- **Verified**, the identity gets [add-ons](#admin-pages) (`added_by` `verification`), which outlive its plan: the public
  home page, email, and at least Registered's storage (`minimum-storage`) and aliases (`minimum-email-aliases`). So it has the
  more of what its plan and Registered give (but on a group plan only its share of the storage, the buyer too), and never less than before. From `free` it moves to Registered; on any other
  plan it stays, and goes to Registered instead of `free` when a paid one runs out, with the more of the two. They do not override an admin's "off"
  (the hourly check gives nothing new to someone whose page is off), nor a move to `free` an admin made since, and keep Registered's values from when they verified. Someone verified before verifying gave all this gets it within the
  hour (`GiveDueAsync`). Revoking and resetting take all this back, and Registered too when verifying gave it: not one an
  invitation code or an admin gave. The hourly check finishes a revoke that stopped half way. The page shows once the owner picks a theme in their Homebase.
- **Someone who has a public page already** is offered it too, when their host says they have no email, or they have less
  storage than Registered gives. The admin page of every plan nobody pays for says what verifying does to it.
- **The offer** is a banner on `/`, `/upgrade` and `/account`, and a page of its own after signing in, unless
  they came to buy, join or administer, or said **Not now** in the last 30 days.
- **Coming to verify** (the banner's button, or the public page button in the Homebase app, which adds `&next=verify`
  to its upgrade link) lands on that page after signing in, so they see why: a public profile, a blog and email, with
  links out to homebase.id/blog and homebase.id/mail. Its button goes on to the card form.
- **Someone verified** sees a "Verified" badge on their plan there instead, with a link to their page. If their host says
  the page is off when it should be on (changed by hand with `odin-admin`, say), a button sets it again
  (`/account/verify/on`), with no card; the reconcile does too. To keep a page off, revoke, or turn it off on the admin
  page.
- **Admins** see it on the identity's page, with **Revoke** (they cannot verify again), **Restore**, and **Reset** (as if
  they had never verified: they are offered it again; not for one charged back). A purchase charged back later is marked
  there and logged as an error; nothing is revoked by itself.

Kept in `identity_verifications` and `card_checks`. Those made with a `test_` key do not count once the key is `live_`,
but the public pages they gave stay until taken away on the admin page.

## Upgrade page

Where an owner gets a bigger plan. Their owner console sends them to
`https://<RavenHosting__PublicDomain>/upgrade?id=<identity>&host=<provisioning domain>` (set odin-core's
`Registry__UpgradeUrl` to `https://<RavenHosting__PublicDomain>/upgrade`; the host adds `id` and `host`).

1. **Sign in with YouAuth**, as a domain client, done on this server (odin-core
   `docs/youauth-unified-authorization.md`). The service makes a P-384 key pair and a single-use state that
   lasts 10 minutes, kept in the database with the private key sealed by data protection, and sends the browser
   to `https://<identity>/api/owner/v1/youauth/authorize` (`client_id` = the public domain, `client_type=domain`,
   `cipher=aes-gcm`). The owner is usually already signed in to their identity, so there is no password; the
   first time there is a consent screen naming this service. The link from the owner console, or any other from
   elsewhere (`Sec-Fetch-Site`), starts it by itself, or goes straight on when that identity is signed in already.
   When someone else is signed in, it shows this site's own form, which says who, and asks first.
2. **Callback** (`/upgrade/youauth-callback`): only the browser the sign-in was begun in can finish it (a cookie named after
   the state). The state is taken once; the service derives the exchange secret,
   trades its digest at `https://<identity>/api/owner/v1/youauth/token`, and opens the token (AES-GCM; an
   identity answering `aes-cbc` is refused as a downgrade). A token that opens is the proof the owner of that
   identity is here. The session is a data-protected cookie for the whole site, for 30 days from the last visit (renewed while in use). The admin pages want a sign-in from the last 7 days, however often they are used. The cookie also keeps the
   display name on the identity's public profile card (`GET https://<identity>/pub/profile`, odin-core), fetched once
   here and best effort: none when the card has no name of its own, there is no card, or it cannot be reached. The
   header shows the owner as their public photo (`https://<identity>/pub/image`, loaded by the browser; the identity
   serves a placeholder when there is none) beside that name, with the identity under it, or the identity alone.
3. **Choose** (`/upgrade`): the paid plans, as on the home page, smallest first: name,
   description, prices (each term by the month, what is billed, and what it saves on paying monthly when it does), and what
   the plan gives. Above them, **Your plan now**:
   what the identity's host says it has (`GET /api/plans/v1/identities/{identity}`, asked as grants find it), which
   may differ from what this service last set: the plan's name, how full it is ("12% of 60 GB used", then "7.2 GB
   used · 52.8 GB free", by `StorageUse`, the owner console's rules), its public home page and whether it is full.
   The card with its plan Id is marked "Your plan"; every other says how it compares ("940 GB more than now", "Less
   than you have now (1 TB)"), and one smaller than what the identity stores cannot be chosen, confirmed or bought
   (`PlanFit`). Anything a newer host adds to its answer is kept (`IdentityOnHost.More`).
4. **Confirm** (`/upgrade/confirm?plan=<id>`): "Change your plan from A to B" (on a group plan, a note that the buyer takes
   one of its seats), then **How would you like to pay?**, one choice per term (the
   shortest chosen), and **Continue to checkout**. Someone who already pays for a plan is told this changes it.
5. **Test checkout** (`/upgrade/checkout?plan=<id>&months=<term>`): an order summary with the term's price, and a
   card form under a banner saying
   **no payment is taken**. The card fields have no names, so the browser never sends them; the server reads only
   `planId` and `months` and ignores anything else. **Complete purchase** posts it. A plan sold for one term needs
   no `months`; for several, a term it isn't sold for is a 400 that sends you back to choose.
6. **The stand-in for payment** (`POST /upgrade/checkout`): it buys the plan for the term, a
   [subscription](#subscriptions) with its first invoice paid by `test-checkout`, which sets the plan on the
   buyer's host straight away (or keeps trying), and redirects to done.
7. **Done** (`/upgrade/done?subscription=<id>`, only for the signed-in identity's own): "You're on B", or that the
   change is on its way, or that it failed, with the price and when it renews; then **Back to your Homebase**, or
   on a group plan **Name the people on it** (`/account`).

A plan not for sale cannot be confirmed, checked out or bought (400). The done page names the plan bought even
once it is no longer for sale.

The pages are Razor components (`src/Raven.Hosting/Components`), rendered on the server by the endpoints in
`UpgradePage.cs`, with no JavaScript. They are in Raven Hosting's "Ember Glow" brand (light theme):
`wwwroot/assets/site.css` holds the palette (off-white pages, white cards, Night and Ink text, Ember accents), the type
and the components, checked for WCAG 2.2 AA contrast. Sora and Inter (SIL Open Font License, licences beside them) are
served from `wwwroot/assets/fonts`, so nothing loads from anyone else. The brand's marks are in `wwwroot/assets/brand`
and its icons (favicons, app icons, `site.webmanifest`) at the site root. A plan for sale with no price yet is not shown.

**Back to your Homebase** goes to `https://<identity>/owner/settings/plan` (`UpgradePage.ReturnUrl`, the one
place to change it).

`/.well-known/youauth-client.json` names the service (`RavenHosting__DisplayName`) and its callback, so the
identity's consent screen shows the name and accepts no other callback.

Security:

- `id` and `host` are hints anyone can write into a link. The identity is the one the service stored with the
  state and then completed the token exchange with, never `id` or the callback's `identity`; `host` is used only
  if it is a known host, and only to decide which host to ask first.
- Forms carry an antiforgery token; the session and antiforgery cookies are `Secure` and `HttpOnly`.
- The data-protection keys are in the database (`data_protection_keys`), so sessions and logins in progress
  survive a restart. They are not encrypted at rest (the service logs a warning saying so): protect the
  database file.

## Admin pages

`/admin` on the site does everything `raven.sh` does with the create key, for people rather than a shared key, in
three groups:

- **Subscriptions:** every identity's [subscription](#subscriptions), filterable (paid, free, expiring, in grace,
  host not in sync, with add-ons); each one's page with its plan, until when, what it gets with its add-ons, its host (asked as the page opens, so
  "in sync" means the host agrees, and "out of step" says what it has instead; the lists say only "set"),
  whose paid plan it is on, the subscription it pays for (term, auto-renew on or off, members and shares, invoices
  with **Mark paid** and a reference, **Charge saved card now** (no waiting for the worker; noted with the admin, and
  not counted among the worker's tries) and **Void** (auto-renew goes off too, so the term is not billed again),
  **Extend**, **End now**: members to free, open invoices voided, nothing refunded; both refused while a card payment
  for an open invoice is being processed, and an End now stopped part way can be run again), its card payments
  (each try, what Mollie said, **Refund**), its billing details (as its owner can set them), add-ons, changing its
  plan, and its history. **Plans**, their seats and their prices. **Payments** (`/admin/payments`): payments Mollie
  took that the site could not use, kept in `payment_alerts` (paid but not applied, or paid twice on one checkout),
  with **Refund** and **Mark resolved**; an alert is resolved by itself when its payment is applied after all. A
  refund (`POST /admin/payments/refund`) gives the whole amount back at Mollie and leaves the plan as it is. It is
  noted in `card_refunds` before Mollie is asked, so it is never given twice: one with no answer heard is checked
  with Mollie on the next try. A payment that was paid but not applied becomes `refunded`, and is never applied.
  **Revenue** (`/admin/revenue`): monthly recurring revenue (each running paid subscription's price ÷ its months),
  saved-card renewals that failed this month, and invoices paid and refunds by month for 12 months; test checkouts
  are left out, and while Mollie is in test mode the page says its card payments are test ones.
- **Marketing:** invitation codes (make, change, disable, take or give back a use as a signup would, copy the code
  or its sign-up link); **Channels**, the code stats by source, each channel opening to who signed up with it, with which code, and
  the subscription each has now; **Renewals**, paid subscriptions running out in 7, 30
  or 90 days or in their grace, with their owner, seats, auto-renew and any open invoice, and those moved back to
  free, with a CSV export; **Traffic**, the site's own page counts ([Traffic](#traffic)).
- **Safety:** **Abuse reports**, filed on the site's `/report` page ("Report abuse"); **Sign-up guard**, its limits and
  whether it refuses anyone ([Sign-up guard](#sign-up-guard)).

The overview shows how each group stands and the subscriptions that need a look. With Mollie on, a badge in the bar
says **Mollie test mode** (no money moves) or **Mollie live**. **Checkout** (who may buy) is a
beta switch, not a tab: while it is closed, a strip under the menu says so and links to it.

- **Who:** admins sign in with their own Homebase identity, the same YouAuth sign-in as the upgrade page (from the last 7 days).
  Who is an admin is a list in the database, managed with the create key: `raven.sh admins add <identity>`, `admins
  remove`, `admins` (`/api/v1/admins`: `GET /`, `PUT /<identity>`, `DELETE /<identity>`). There are none at first.
  Someone not signed in is sent to sign in and back (`/sign-in?next=admin`); someone signed in who is not an admin
  gets a 404 "Not found". Admins see an **Admin** link in the site's header.
- **Changes** are forms with the antiforgery token, each answered with a redirect back saying what it did or why
  it was refused; a refused form comes back as it was sent. Each change is logged (`Raven.Hosting.Admin`) with who
  made it.
- **Look:** Tailwind CSS, responsive, its own stylesheet apart from the site's: `src/Raven.Hosting/Styles/admin.css`
  and the classes in `Components/Admin/` build into `wwwroot/assets/admin.css`, which is committed. After changing
  an admin page's classes, run `./build-admin-css.sh` (it fetches Tailwind's standalone CLI, pinned and checksummed,
  into `.tools/`; no Node). CI fails when the committed stylesheet is not what the sources build
  (`./build-admin-css.sh --check`).

## Sign-up guard

Limits how many identities can be created, so nobody can mass-create junk ones. Its own library,
`src/Homebase.SignupGuard`, which knows nothing of this service or the web. Creating an identity takes a **pass**, and
only so many are given:

| Limit | Counts | Over it |
|---|---|---|
| Daily and hourly cap | everyone, on every identity host | `busy` |
| Address, in a day and in 30 days | one IP address; for IPv6 its /64 | `later` |
| Subnet, in a day | `a.b.c.*`; for IPv6 the /48 | `busy` |
| Network, in a day | one internet or hosting provider (AS number) | `busy` |

- **Admins** set the limits on **Safety -> Sign-up guard** (`/admin/signup-guard`). There are no defaults. A new guard is
  in **Watch only**: it counts and alerts but refuses nobody. It can be turned **On** once every limit is set. Trusted IP
  addresses skip all but the caps; test servers' sign-ups are never refused or counted. Every change is kept with who
  made it.
- **Invitation codes** are required on every identity host until an admin turns that off for one, on the same page. Someone
  without a code gets no plan, and no public page until they verify a card or have a plan with one; a code they do enter must
  be valid. Turn the guard on first: without codes it is what holds back junk sign-ups.
- **Windows roll:** the last 24 hours, not the calendar day. A pass counts from when it is given, used or not. It works
  once, for one name, for an hour (7 days for someone's own domain).
- **Networks** come from [iptoasn.com](https://iptoasn.com)'s list (public domain), fetched weekly and searched here: no
  visitor's address is sent anywhere. Without the list that one limit is skipped.
- **Where:** its own SQLite file, `RavenHosting__SignupGuardDatabasePath`, by default `signup-guard.db` beside the main
  database. **Back it up too:** it holds the limits. If it is lost, the guard starts again in Watch only, with no chat connected. Its tables are
  made and changed by the numbered list in `GuardDatabase.Migrations`; add to it, never edit one that has shipped.
- **How long:** sign-up records, which hold IP addresses and emails, are deleted after 90 days, as are the names of new identities; only how
  many there were is kept.

### Resetting

On the same page. **Reset** beside a limit starts its count again for everyone. **Clear an address** makes the sign-ups so far
from one address or range stop counting towards the address, subnet and network limits, though not the two caps. Both are in
the list of changes, the address for 90 days, and raise the alert `limit_reset`.

### Alerts

Each is a log line starting `SIGNUP_GUARD_ALERT`, whose event and field names do not change:

`SIGNUP_GUARD_ALERT event=daily_cap_half count=250 cap=500 region=createme.eu.example:200,createme.na.example:50 top_network=AS64500:180`

Events: `daily_cap_half`, `daily_cap_full`, `hourly_cap_half`, `hourly_cap_full`, `network_list_stale` (the list is over 90 days old, by its source), `not_configured`,
`visitor_ip_private` (an identity host is sending its load balancer's address, not the visitor's), each at most once a day, the list's once a week
(once an hour for the hourly cap; again after the cap is changed); and `mode_changed`, `limit_changed` and `limit_reset`,
every time. `abuse_report` is for each report filed on `/report`: its number and where to read it, never what they wrote. After five
in an hour comes an `abuse_reports_many`, at most once an hour, then nothing until some of them are an hour old.

### Reports

How it is going, for the same places as the alerts, but with the marker `SIGNUP_GUARD_REPORT`:

- **`daily_summary`**, at 13:00 UTC: yesterday's new identities, the day before's, how many sign-ups were over a limit, and
  whether all is well (`status=ok`, or `check` with the `problems`). **It is sent every day, so a day without one means
  something is wrong.**
- **`weekly_summary`**, on Mondays: the same for last week, with its busiest day.
- **`milestone`:** 10, 25, 50, 100, 250, 500, 1000 and so on.

Days are UTC days. An identity counts when `/use` answers `used`, with or without a pass, unless its server is a test server.

### Chat alerts

They can also be posted to a Homebase chat group, by an identity that is a member of it. An admin sets this up on
**Safety -> Chat alerts** (`/admin/chat`):

1. **Connect** the identity: its owner signs in there and allows the app **Raven Alerts**.
2. Choose one of its groups, send a test message, and turn it on.

- **What is posted** is chosen on that page, by kind and, for these three, by detail:
  - **Each new identity** (`new_identity`): its name, plan, invitation code, who the code is from, and the server. It is told
    five minutes after its invitation code or pass was used, so one that fails and is given back within that time is not. After 30 in
    an hour comes a message that there are more, at most once an hour. The same goes for plans
    and for cards.
  - **Each plan bought** (`purchase`): who, the plan and the one before, the price and how it was paid. Renewals are not.
  - **Each card verified** (`card_verified`): who a $0 card check verified. Never anything of the card. A buyer, who is
    verified too, is told only as a plan bought.

  These three name people, so they are not in the log like the alerts. When the chat identity cannot be reached they wait, and
  are tried every 15 minutes for 6 hours.
- **Use an identity made only for this.** The app can read all of that identity's chats, which it needs to see who is in
  the group. Every other member has to be connected to it.
- **It ends after a year**, however much it is used. From 30 days before, an alert (`chat_connection_ending`, weekly)
  says to connect it again; that keeps the group.
- **The log has every other alert too.** One that cannot be posted is tried three times, then logged as `event=chat_failed`
  and shown on the page. It is not posted later. When an answer is lost it may be posted twice, rather than not at all.
  Members the identity cannot send to are named on the page. While alerts are on, the connection is checked once a day.
- **What is stored**, in the guard's database: the identity, the group's id and name, and the token and secret the
  identity is called with, encrypted with this service's own keys. Removing Raven Alerts at the identity makes them
  useless.
- **Code:** `src/Homebase.SignupGuard/Chat`, which follows chat-kmp's message format and odin-core's V2 drive API; the
  sign-in is `ChatAlertsApp` and `YouAuthLogin`. It works while the Chat drive is a Server Share drive, and has to change
  with it when it becomes Private.

To send alerts anywhere else, register another `IGuardAlertRecipient` in `Program.cs`.

### API (`/api/v1/signup-guard`, signup key)

| Call | Body | Answer |
|---|---|---|
| `POST /check` | `ip`, `server`, optional `passId` | `answer`: `pass`, `busy` or `later`; `pass` while they hold a good pass. Gives no pass, and counts only that someone was turned away. `codeRequired`: as `POST /invitation-code` says |
| `POST /request` | `domain`, `ip`, `server`, optional `ownDomain`, `passId`, `cookieId`, `email`, `invitationCode` | `answer`, and with `pass` its `passId` and `expiresAt`. Sent again with a pass still good for the name, or from the same `ip` for the same name, gives the same one |
| `POST /validate` | `passId`, `domain`, `server` | `valid`: the pass is good for that name. Uses nothing; asked before any DNS is made. In Watch only, and for a test server, always true |
| `POST /use` | `passId`, `domain`, `server`, optional `withoutCode` | `used`. In Watch only, and for a test server, always true. With `withoutCode`, also the free plan they start on: `plan` with `planId`, `quotaBytes`, `publicWebPresence`, `emailEnabled` and `emailAliasLimit` |
| `POST /undo-use` | `passId`, `domain`, `server`, and `withoutCode` as sent to `/use` | 204; the pass can be used again, up to 15 minutes past its usual time, and the plan `/use` started them on is taken back |
| `POST /invitation-code` | `server` | `required`: whether signing up on that host takes an invitation code |

A pass is good only for the `server` it was given for. One given over a limit while in Watch only stops working when the
guard is turned on. Then the passes already given are judged again by the settings as they are now; when the trusted
addresses or test servers change, only those of what joined or left the list. A pass used while the guard was
on stays counted.

`ip` is the visitor's address and `server` the identity host's provisioning domain. A `passId` is a secret: whoever has it
can use the pass.

## Traffic

The site counts its own traffic, in `Analytics.cs`: no scripts, no cookies, no third party. Every GET for a page is
noted in memory once it is answered (not static files, `/admin`, `/api`, `/ping`, `/.well-known`, the YouAuth
callback); `AnalyticsWorker` writes them in batches every 5 seconds, and what is left when the service stops. With
more than 10,000 waiting, new ones are dropped and logged; a failed write is logged and never fails the request.

- **Where:** its own SQLite file, `RavenHosting__AnalyticsDatabasePath`, by default `analytics.db` beside the main
  database: page views never hold up a purchase, and the file can be lost or deleted without harm.
- **What:** the path (a join link's token is dropped: `/join/…`), status, referring site (host only, not this one),
  `utm_source`, device (mobile, desktop, or bot from the user agent), and a visitor hash: an HMAC of the address and
  user agent with a salt made each day (UTC) and deleted the day after. No address or user agent is stored, and a
  visitor is counted for a day but never followed from one to the next.
- **How long:** each view is kept 90 days. Hourly, every finished day is rolled up into `daily_totals` and
  `daily_pages`, kept for good.
- **Seeing it:** **Marketing → Traffic** (`/admin/traffic?days=1|7|30|90`): visitors and views, bots and 404s, visitors
  per day, the steps towards buying (`/`, `/sign-in`, `/upgrade/confirm`, `/upgrade/checkout`, `/upgrade/done`,
  visitors who reached each), top pages, referrers, campaigns, devices, pages not found, and every month. A view is
  a page answered 2xx to someone not a bot; visitors are counted afresh each day, so over several days they add up.

## Configuration

| Key | Value |
|---|---|
| `RavenHosting__SignupGuardDatabasePath` | optional; the [sign-up guard](#sign-up-guard). Defaults to `signup-guard.db` beside the database |
| `RavenHosting__NetworkListUrl` | optional; the sign-up guard's network list. Defaults to iptoasn.com's; empty: none, and no network limit |
| `RavenHosting__DatabasePath` | required; e.g. `/data/invitation-codes.db`, on a persistent volume |
| `RavenHosting__AnalyticsDatabasePath` | optional; the [traffic](#traffic) counts. Defaults to `analytics.db` beside the database |
| `RavenHosting__SignupApiKey` | required; the signup key, for the identity hosts |
| `RavenHosting__CreateApiKey` | required; the create key, for admins |
| `RavenHosting__RequestsPerMinutePerIp` | optional, default 300; more than that from one client is a 429 |
| `RavenHosting__IdentityHosts__0`, `__1`, ... | optional; the identity hosts' provisioning domains, e.g. `provisioning.demo.dominion.id`. None: grants stay pending |
| `RavenHosting__AccountServiceApiKey` | required with hosts; the plan key, the same on every host (odin-core `Registry__AccountService__ApiKey`). Give it only to Homebase-run hosts |
| `RavenHosting__GrantRetryIntervalSeconds` | optional, default 60; how often due grants are tried |
| `RavenHosting__ReconcileIntervalHours` | optional, default 24 |
| `RavenHosting__PublicDomain` | optional; the service's own public domain, e.g. `ravenhosting.cloud`: its YouAuth client id and where the site and `/upgrade` are. None: both are off (404) |
| `RavenHosting__DisplayName` | optional; what the identity's consent screen calls the service. Defaults to the public domain |
| `RavenHosting__ReportMail__ApiKey` | optional; an SMTP2GO API key allowed `/email/send`. None of the three: [report mail](#report-mail) is off; only some, or all without `PublicDomain`: startup fails |
| `RavenHosting__ReportMail__From` | required with the key; the sender, on a domain SMTP2GO has verified, e.g. `no-reply@ravenhosting.cloud` |
| `RavenHosting__ReportMail__To__0`, `__1`, ... | required with the key; who gets the notices, e.g. `info@homebase.id` |
| `RavenHosting__Mollie__ApiKey` | optional, secret; a Mollie `test_` or `live_` API key. Neither Mollie setting: [payments](#payments) are off and the checkout is a test one; only one: startup fails |
| `RavenHosting__Mollie__ProfileId` | required with the key; the website profile's `pfl_` Id, public |

SQLite means **one instance**, and the database file and the sign-up guard's should be backed up (the analytics file need
not be).

Against junk traffic: a request without the right key is refused before its body is read, a body over 4 KB
is a 413, and each client IP gets `RequestsPerMinutePerIp`. The client IP comes from Caddy's `X-Forwarded-For`,
which is trusted only from loopback and private addresses. Volume floods have to be stopped before the box,
by a firewall or a CDN.

Keys are 32 random bytes, base64url: `openssl rand -base64 32 | tr '+/' '-_' | tr -d '='`. Give the
signup key to Homebase-run identity hosts only (`Registry__InvitationCodeService__ApiKey` in odin-core),
never to self-hosted servers.

## Known gaps

- Grants are kept in this service: it now holds which identities were given which plans, and why.
- The plan key lets its holder set any identity's plan on every host; it cannot do anything else there.
- Without Mollie configured the upgrade page takes no payment: completing the test checkout, or paying an invoice on
  `/account`, marks it paid. Nobody is told an invoice is open or a renewal charge failed, other than on `/account`
  and Renewals (no owner email addresses are kept). Refunds are made by hand in Mollie's dashboard; a refund does not change the subscription.
- A change of plan takes effect at once; there is no downgrade at renewal, and no proration.

- Requests are limited per client IP. Only odin-core can limit the people behind its public signup page, so
  that limit belongs there.
- An identity host that crashes between taking a use and registering leaks that use.
- Codes stay valid after their owner is deleted, until someone disables them.
