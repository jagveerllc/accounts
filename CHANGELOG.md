# Changelog

Releases are tags `vX.Y.Z` on `main`; each publishes `accounts-backend`, `accounts-frontend`, `accounts-keycloak` and the
`accounts` and `identity` charts to a registry that is private for now (`cloudbuild/release.yaml`; no
GitHub Release). The annotated tag's message is the release's summary below.

## 0.47.0 (2027-01-02)

Ayrport has one kind of title from 0.60.0 on. This release goes with it: **deploy Ayrport 0.60.0 right after it**, in
[this order](docs/marketplace.md#check-product-delivery) where people can buy something.

- **Every title of Ayrport has its page at `/artifacts/{id}`.** Purchases, the way back from a checkout and the review of a listing link there. An older Ayrport
  doesn't have that page.
- **An operator's own offers are checked like those of creators.** Right before a checkout opens or goes on, Accounts asks Ayrport whether it can deliver
  what is sold. Before, only what creators sell was asked for, and a title that was taken offline could still be paid for within 15 minutes.
- **To do** where `AcceptOrders` is on and Ayrport has an enabled offer of kind `sale`, `monthly` or `yearly`: set `Marketplace:DeliveryChecks:<instance>` with its
  `Url` and `Secret`. Without it Accounts doesn't start. `installation.mjs --marketplace` names each app that needs it. An operator's tips and other apps need nothing.
- **An assistant needs a permission of its own for private projects in Studio**: `ayrport.project`, together with `ayrport.write`. Connections that exist go on without it.
  Connect the assistant again to give it.
- **Ayrport can count its AI.** The example catalog and Ayrport's descriptor have the feature `ai` and the meter `ayrport.ai_tokens`. No plan includes more usage
  than before: what the AI in Studio uses counts against what a workspace already has, such as the monthly allowance of a Personal workspace. It costs nothing until
  a catalog has both and Ayrport has a provider.
- **To do** to offer it: add `ai` to the `Features` of Ayrport's tiers in the catalog, and `ayrport.ai_tokens` with its price to its `Meters`.
- **To do** with an explicit `ProductDescriptors` map in the catalog: take over `features`, `meters`, `meterUnits`, `marketplace` and `connectorScopes` from Ayrport's
  `deploy/product.json`.
- **To do** with an installation file: remove `config.catalog` and `config.stories` from each Ayrport, which has no such choice any more, and write
  `workDomain` for `gameDomain`, because Ayrport says "work" for whatever people publish now. One with `config.features.processing` needs it.
  `config.features.authoring` turns Studio's own tools on or off.
- The Compose file that `installation.mjs` writes tells Ayrport's web app where works come from. Without it, the app's own policy blocked every one of them.
- A buyer whose title can't be delivered reads that, where the page sent them back to the app or spoke of a new price. The code is `409 product-check-failed`.
  `403 product-check-required` still means that the app has to be opened first.
- An app can pause a listing without repeating the type of the work.
- **Text fields and lists have an edge that one can see**, in the account center and on the sign-in pages: at least 3:1 against what is around them (shared packages 0.1.11).
- The web app serves the licenses of its npm dependencies at `/3rdpartylicenses.txt`. Whoever passes on its image passes them on too.

## 0.46.0 (2026-12-31)

- **New accounts can be asked to confirm their age and to agree to the terms**, on a page after the first sign-in, with a password or with Google. It is off
  until the installation has `realm.terms` in the identity chart, or `minimumAge` in its [installation file](docs/self-hosting.md). Declining leads back
  to the app without a sign-in. Accounts from before aren't asked. [What it keeps](identity/README.md#age-and-terms).

## 0.45.0 (2026-12-30)

- **Any app can have a creator marketplace.** Applications, listings, prices, checkout, tax, receipts, refunds and payouts know no app any more. What people
  sell in one is in its product descriptor: `marketplace.items` has each type of work with its name, its page and its tax code, and `marketplace.sellAt` the page
  where a price is set. Before, Accounts' own code listed the types of Ayrport. [Creator listings](docs/creator-listings.md#give-an-app-a-marketplace) says
  what an app does to get one. Nothing changes for what is on sale, and only Ayrport's descriptor has it so far.
- **To do** with an explicit `ProductDescriptors` map in the catalog: take over `marketplace` from Ayrport's `deploy/product.json`. An instance in
  `Marketplace:CreatorProducts` whose descriptor lacks it stops startup. A catalog without the map needs nothing. Going back to an older
  version needs the older map too, because it refuses a section that it doesn't know.
- `artifactType` of a listing has to be a type of the product. `GET /api/config` has `marketplace` for each product that people sell in.
- A seller's page links to every app in which they can set a price. Purchases and the page before a checkout no longer call everything a "title".
- The calls between an app and Accounts about selling are in the shared packages 0.1.10, for both sides.
- A renewal counts as paid only when its own invoice is. A late message about a finished checkout could mark an unpaid renewal as paid.
- An invite link that was renewed or revoked a moment ago no longer lets somebody join.
- Somebody whom a notice from Support reaches in several ways, directly and through their Teams, gets it once.

## 0.44.1 (2026-12-30)

- **The menu behind the picture has no Settings any more.** It led to **General** under **You**, while a workspace has **Settings** of its own. Both are in the
  navigation beside each page.

## 0.44.0 (2026-12-30)

What operators decide in Administration is simpler: one entry for each payment, one record for each decision, one place to find it.

- **Payments and refunds has one entry for each payment.** It says what was paid and returned, what the buyer wrote, the seller's share, and what happened with the
  reasons that were given. **To decide** lists what somebody can act on now, **All payments** the rest. "Buyers who need help" and "Creator balances" are gone:
  what a buyer asks is answered on the payment, and the share of a seller who left is paid out or booked as a loss there.
- **A refund doesn't open a help case any more.** Only a buyer who writes has one.
- **A bank's dispute waits for the operator only while Stripe takes an answer to it**, with that date. Before, it stood there until the bank had decided.
- **Hold payouts** and **Resume payouts** are actions of a seller, whose entry shows what wasn't paid out yet. All fees and limits change in one form.
- With one operator, a decision is one row in the database instead of up to three. A tax return that was filed says who recorded it, without a second list.
- **For the settings of Administration**: the permissions `remedies.*` and `balances.*` are gone. New are `marketplace.reply`, `.close`, `.qualify` and `.absorb`, and
  `creators.withhold`, `.payout` and `.terms` in place of the six permissions for single fees and limits. The manifest has another hash.
- The migration `OneRecordPerPayment` adds a column and removes the trigger that opened those cases. 0.43.0 also runs with it.

## 0.43.0 (2026-12-30)

- **The navigation has everything.** The menu beside each page lists the workspace's pages, then the person's with their profile, then **Marketplace** with
  **Purchases** and **Selling**, and for operators their pages. Profile, purchases and what operators do were only in the menu behind the picture, which now
  has the profile, the account, settings and signing out. On a phone, **All pages** opens the list.
- **Plans and Billing are two pages with nothing on both.** **Plans** shows the plan beside the others, and every way to change it: an app, All Apps, the interval,
  seats. **Billing** says what is paid, when and how: the next payment, credit, on-demand usage, invoices, and cancelling or resuming. The public page
  `/pricing` is gone.
- A checkout for a plan ends on Plans, one for credit on Billing. `links.upgrade` of `402 usage-limit` and `402 feature-not-included` leads to Plans.
- **Purchases and Selling are separate pages.** `/marketplace?view=…` leads to `/marketplace/selling`. An app that names no title opens the purchases.
- **A profile has one address**: `/profile` for a person, and a page of the Team's settings for a Team. `/profiles/{id}` leads there. A changed handle no longer
  leaves the page without its workspace.
- **Your account** is the name, sign-in, the data and deleting it. **Change your name** leads to the sign-in service. Invitation emails are under **Email**.
- The overview shows the plan, the usage that is left and the members of a Team, each with a link to its page.
- Without a last-used workspace, the account center opens the Personal one instead of asking.
- What an operator decides about payments is at `/marketplace/review`. `GET /api/marketplace` no longer says `admin`.
- `Navigation:LandingPage` can be `plans`.
- **A buyer gets an email when Stripe confirms a full refund**, and one correction if Stripe takes it back.
- **A purchase whose title is gone for good is reviewed**: the operator holds its payment, then refunds it or lets it continue (`marketplace.loss`).
- `Marketplace:ExpectedCreatorPolicy` pins the published terms for sellers: Accounts takes no new sale on others.
- Upgraded: the shared packages 0.1.9.

## 0.42.0 (2026-12-30)

- **Every purchase has its receipt.** **Receipt** on the Marketplace page opens Stripe's receipt of that payment, also of each payment of a membership,
  with the tax, how it was paid and any refund. The order number and the terms are under **Order number and terms**.
- A product can show a person what they bought of it: `POST /v1/commerce/purchases` answers every resource of the product that they have access to, the
  latest purchase first. Ayrport lists them on its Saved page from 0.57.0 on.

## 0.41.0 (2026-12-30)

- A product can show a creator what one title sold, next to its own statistics: `POST /v1/commerce/sales` answers the seller's totals for a
  period and altogether, and never who bought or when. Ayrport's Creator studio shows them from 0.56.0 on.
- The page to connect an assistant to Ayrport says that it can name the price of an owner's draft.

## 0.40.0 (2026-12-30)

- **The Marketplace page is simpler for buyers.** There is one list of purchases in place of recent ones, all of them and memberships. Memberships,
  with their cancel button, are shown only to somebody who has one. Each purchase says in plain words what it is, whether it can be opened and until
  when a full refund is possible. The order number and the terms are under **Receipt and terms**.
- **Buying shows only the title that was chosen**, with a way back to it. Who owns it already reads that, and a price that is no longer current leads
  back to the title. After paying, the page shows that purchase alone, with the button that opens it.
- **Request a refund** asks once before it sends the request.
- **Sellers see what they earn from each sale**, what was taken off and when it is ready to be paid. Sections that are empty or said the same twice are gone,
  and somebody who never applied to sell has no **Payouts** tab.
- Fixed: stepping back on Stripe's page led to the list of purchases instead of the title. Checkouts that nobody paid for appeared among the purchases
  and, for the seller, among the sales. A cancelled membership looked as if it still renewed after the page was loaded again. The date for a full
  refund stayed after it had passed. An expired price left the page empty until somebody chose Refresh.
- The pages of `GET /api/marketplace` are `purchases`, `memberships` and `sales` in place of `orders`. `GET /api/marketplace/purchases` replaces
  `/library` and `/memberships`, and `GET /api/marketplace/orders/{id}` reads one order of the buyer. Only the account center uses them.

## 0.39.0 (2026-12-30)

- **The Marketplace page has tabs**: Purchases, Sales, Payouts, Account details, Tax forms and Application. Stripe's views stood below each other and
  cut each other off. Now each has a tab, and a seller sees only the setup form until their payouts are set up.
- A seller who isn't set up yet reads that nobody can buy their titles before that. **Open Stripe Express** appears once Stripe has the page for it.
- **The steps of a seller are a list on top**: apply, wait for the review, set up payouts, with the ones that are done. Ayrport shows the same list
  beside the price of a title. What a seller reads no longer speaks of the operator, an enrollment or a revision.
- What went wrong comes into view, also after a click further down the page.
- Prices say "$3.00 plus tax" where they said "before tax".
- **One operator decides in one step.** With `Administration:SoleOperator` there is no request to approve afterwards. The journal keeps both
  entries, and approving no longer asks for a reason.
- **Administration shows what Accounts offers in groups** (Creators, People and access, Plans and prices), and each kind of record under a tab of
  its own. Approvals, and what takes something away from people, are apart from the other actions. With several operators, a tab lists every
  request that waits for a second person, with the current state of its record.
- **Administration shows what a decision is about**: a listing has its title, type, price, seller and page in fields of their own, amounts in
  dollars and states in words. What needs a decision has a tab of its own in each part, and its number is on the overview. A listing says when
  nobody can buy it yet, because Stripe still waits for its seller.
- The parts have plainer names, the most used first: **Sellers and listings**, **Payments and refunds**, **Buyers who need help**, **Payouts to
  sellers**, **Taxes to file**, **New accounts**, **Members of an app**, **Access of a workspace**, **Names and profiles** and **Invitations by email**.
- The email about an approved listing says that people can buy it as soon as the seller's payouts are set up.
- A payment that was sent to Stripe without an answer says so, and offers no action until it can be tried again.
- The footer's links end with Terms, Privacy, Support, Preferences and the source code. Preferences was called Analytics preferences. The shared
  packages are 0.1.8.
- **To update**: this needs Administration 0.3.0, so update that first. The manifest has changed. Generate it, for one operator with the new word
  `one-operator` ([guide](docs/administration.md#one-operator)), and pin it. Requests that still wait have to be made again.

## 0.37.0 (2026-12-29)

- **A creator's title goes on sale by itself once it is approved.** A connected app sends the title, its price and its rating with one action,
  `offer`, in place of submit, publish and resume, and a sale that was stopped starts again without a review when nothing changed
  ([listing protocol](docs/creator-listings.md#listing-protocol)). An app with creators' sales needs the version that goes with this one.
- An app can ask what a seller still has to do (apply, wait, set up payouts), and tell them while they write.
- Reviewers see a title's content rating.

## 0.36.2 (2026-12-29)

- What a creator owes after a refund is also taken back when they only make small sales: their shares wait until together they cover it.
- A payment for a creator's title waits for the operator when the billing address is outside the country the buyer confirmed. Checkout asks for
  the address where automatic tax doesn't.
- The account export has the state that a purchase was taxed in. The figures beside a tax return count chargebacks too.
- Notices to a team no longer go to people whose account, or whose team, is deleted.

## 0.36.1 (2026-12-29)

- Signing in with Google asks for the code of an authenticator app when the account has one, as signing in with a password does.
- "Forgot password?" ends with a new password, which is then used to sign in.

## 0.36.0 (2026-12-29)

- One person who runs an installation alone can take both steps of every review with `Administration:SoleOperator`: people, prices, creators,
  payments, order cases and appeals.
- **Creators can sell their work for real money** ([guide](docs/creator-marketplace.md)): people apply, set up payouts with Stripe, list titles in a
  connected app and set prices. Buyers pay through Stripe Checkout, keep their purchases in the account center, and can ask for a refund or
  help. They confirm separately that they buy a license, and when it can end. Operators review it all in Administration. Off by default.
- **Sales tax on creators' titles**: with `Stripe:AutomaticTax`, Stripe taxes each title by its kind and sends the buyer a receipt. Creators see their
  sales by month and state and download their tax forms in the account center. Administration lists the operator's returns and forms with their
  due dates (`Marketplace:TaxTasks`).
- **Creators' shares stay in the operator's Stripe balance** until they are due with `Marketplace:ReserveShares`. A share that the balance
  doesn't cover is tried again, and what a creator owes after a refund is taken back once they have a new share.
- Operators can hold a seller's payouts, and an email tells them of transfers and orders that Stripe hasn't answered.
- The preview of a plan's next invoice shows sales tax only when that subscription has it.
- Guides: every setting of [Administration and Support](docs/configuration.md#administration-and-support), and how
  [one person](docs/administration-installation.md#one-person) adds them to an installation.

## 0.35.0 (2026-12-29)

- Accounts reads [app-owned product descriptors](docs/configuration.md#product-descriptors) for catalog validation,
  quota bounds, add-ons, paid features and serving rights. The installer includes only the selected contracts.
  Existing catalogs for the six original products continue to load without an explicit registry.
- **Administration can run this installation** ([guide](docs/administration.md)): admissions and access, profiles and handles, invitations,
  prices and the marketplace, each delegated by its own setting and approved by a second person. All of it is off by default.
- **Reports, appeals and bug reports can move to Support**, Administration's public site. Accounts forwards reports about profiles and agents
  with a copy of what the person saw, and emails reviewers and everybody concerned about their cases.
- **The sign-in realm has Administration's operators in it** ([sign-in service](identity/README.md)): chart `realm.administration` adds the console's and
  Support's clients. The console asks for a password and an authenticator app each time, whatever the session. Off by default.
- One person who runs an installation alone can approve their own requests with `Administration:SoleOperator`, except about themselves, prices
  and the marketplace.
- `Operator:Unlimited` may also name operators of `Administration:Grants`.
- New for apps: `POST /v1/workspaces/independence` says whether a person has nothing to do with a workspace.
- The shared packages are 0.1.7.

## 0.34.0 (2026-12-28)

- **Whoever runs an installation can have workspaces without limits.** `Operator:Unlimited` (chart `config.operator.unlimited`) names
  people of `Operator:Subjects`. Each workspace that they created and still own, new ones included, has the Enterprise tier in every app,
  included usage without an end and any number of members. Everybody else keeps their plan, also in a Team that makes such a person an
  Owner. It is empty by default ([configuration](docs/configuration.md#your-installation)).
- The apps also drop their own caps on AI in an hour or a day in those workspaces. The claim says so with `usage` under `unlimited`. This
  needs Arxtic 0.41.0, Biostox 0.33.0 and Xygnal 0.22.0.
- The shared packages are 0.1.5.

## 0.33.1 (2026-12-28)

- **Every event about a dispute counts.** `charge.dispute.updated` and `charge.dispute.funds_reinstated` adjust credit too, not only the
  opening and the closing one. Evidence that changes no amount opens no review ([billing](docs/billing.md)).
- A checkout or plan change that waits for another one checks the role and the seats again before it goes to Stripe.
- Joining, creating or taking over several Teams at the same moment counts one by one against the limits for one person.
- The apps learn of a changed role or plan right after it is saved.

## 0.33.0 (2026-12-27)

- **Deleting a Team, transferring it, and making or inviting an Owner need a sign-in within the last 15 minutes**, as deleting an account does.
  The account center offers to sign in again and comes back. The API answers `403 sign-in-needed`
  ([API](docs/api.md#recent-sign-in)). Creators', operators' and moderators' pages follow the same rule: it was 10 minutes there.
- A lost dispute of a payment for a plan is logged for a person to look at, because the plan isn't taken away by itself
  ([billing](docs/billing.md)).
- Several Teams made at the same moment count one by one against the limits for new Teams.
- After signing in from an assistant's request, the request stays behind the hash of the address.
- The accounts chart refuses a Gemini callback that belongs to a connection a person added, as the server does.
- The sign-in guide says why registering somebody else's address gives nothing, and the realm's tests check it.
- The shared packages are 0.1.3.

## 0.32.0 (2026-12-27)

- **An app that you list with Google can connect.** `Connectors:GeminiApps` (chart `config.connectors.geminiApps`) names the callbacks of your
  own apps in Google's Connected Apps. All others on Google's hosts are still refused
  ([connectors](docs/connectors.md#an-app-listed-with-google)).
- The page where you connect an assistant to Ayrport says that an assistant that may write also reads what is in your titles.
- The shared packages are 0.1.2.

## 0.31.3 (2026-12-27)

- The web server's log leaves out an invite link also when its path is written in capitals or with a second slash, and the page keeps
  its strict headers.
- The example catalog gives Ayrport's Free plan 100 works, as the hosted service does.
- The examples in the guides of the API, billing, settings and sign-in use `example.com`.
- Pull requests are tested with the locked versions, and fail when one has a known serious hole.

## 0.31.2 (2026-12-27)

- The account center's link to its source code opens the source of the running version. Without an own `Links:source` it led to a page that
  doesn't exist.

## 0.31.1 (2026-12-27)

- **A request to connect an assistant keeps its secret out of addresses.** It comes after the hash of the consent page's address and in the
  body of what that page sends, so no server on the way can log it. Assistants notice nothing
  ([connectors](docs/connectors.md#client-registration-and-authorization)).
- The web server's log has no queries and no referrers any more, so no sign-in code, invitation or unsubscribe link either. `/health/` isn't
  public: probes and monitors ask the API's own port.
- Compose publishes the database, Keycloak and the API on this computer only, also when `BIND_ADDRESS` opens the account center to others.
- The charts' network policies keep pods away from the metadata servers of more clouds, also over IPv6.
- The identity chart takes plain origins and paths for `appUrls` and `callbackPath`, and refuses everything else.
- The limit for a message from Stripe counts bytes. It counted characters when the message didn't say its length.
- The example catalog and the examples in the guides have no address of ours.
- The settings page says what a chart makes up by itself, and what that means for Argo CD.
- Only a token that says it is an access token signs anyone in (`typ` is `Bearer`), as Keycloak's do.
- The request limits count an IPv6 network as one visitor.

## 0.31.0 (2026-12-26)

- **Urgent reports come first.** What someone calls unsafe, illegal or malware, and what several reports have hidden, is at the top of the
  moderators' list, and they get an email within the hour instead of the next day ([saas-design.md 12.18](docs/saas-design.md#1218-reports-and-moderation)).
- **A single moderator can answer reports about their own content.** Until now three people could hide it for good, because nobody else
  was there to decide, and no email said so. With a second moderator the other one decides, as before.
- A report's page says what a suspended person can still do, and links to where an operator stops an app for them completely.
- The migration `UrgentReports` adds a column.
- The self-hosting guide's table of fields had two versions of one row.
- **Source code** in the footer leads to the source of exactly the release that runs. If you host Accounts with changed code, set
  `Links:source` to yours ([settings](docs/configuration.md)).
- [TRADEMARKS.md](TRADEMARKS.md) says how the names and logos may be used.
- `links.source` in an installation file is only for changed code, and for Accounts alone. Apps link to their own release.
- Anyone can build this release from its source. What the apps share comes from npmjs.com and nuget.org, so a build needs no login.

## 0.30.1 (2026-12-26)

- The repository has a contributing guide, a security page and a code of conduct, and its notice says who the authors are. The guides and
  examples name no build project of ours.

## 0.30.0 (2026-12-26)

- **Gemini stays connected when its servers renew one connection at the same moment.** The access token before the newest one works for up to a
  minute longer, with its own permissions and never past its own end. Disconnecting ends both at once ([connectors](docs/connectors.md)).
- Plan limits are shown in MiB and GiB, as on the plans.
- A bug report says which page it is about, and leaves private links, keys and what an object holds out of the browser's log.
- For self-hosters: what is sold in the marketplace needs a currency that Stripe takes, or the service doesn't start. The webhook of Stripe has a
  request limit, and wrong keys for `Privacy` stop the start instead of the first request. The chart refuses `config.navigation.order` and
  `config.navigation.hidden`, which did nothing here.
- The example catalog has the rates and limits of the hosted service.
- Shared packages 0.1.0-rc.37. The migration `ConnectorAccessOverlap` adds three columns. Update Accounts before the apps.

## 0.29.0 (2026-12-26)

- **People can report a bug from every app.** With the new setting `BugReports:Email` (Helm: `config.bugReports.email`), "Report a bug" is in the
  menu of every app and of the account center. A dialog takes what went wrong, with a screenshot and the browser's logs unless the person
  leaves them out, and Accounts emails it to that one address. An answer goes to the person. Nothing is kept once the email is sent
  ([saas-design.md 12.17](docs/saas-design.md#1217-notifications-and-your-data)). Without the setting nothing changes.
- Shared packages 0.1.0-rc.36.

## 0.28.0 (2026-12-26)

Released together with 0.29.0.

- **Every plan has every feature of every app.** Plans differ in usage and limits. Caxadia's articles, Team publishing and agents, and
  Ayrport's publishing from a Team, are on Free too. Only Caxadia's paid badge stays with paid plans.
- **A Team on Free can use AI and cloud runs.** Its members use the included usage of their own Personal workspace there, once the team's
  credit is spent. Nobody's own credit or card pays for a team.
- **Credit can be bought on every plan**, Free too.
- **One person owns at most three Teams on Free** (`Tiers.free.TeamsPerOwner` in the catalog; without it there is no limit). A Team with a
  plan doesn't count.
- **An installation that sells nothing has no limits.** With `Billing:Provider=none` every workspace gets what the catalog's Enterprise tier
  gives, and usage doesn't run out. `Billing:FreeLimits=true` keeps Free's limits.
- New limits in the catalog, required at startup: `monthly_delivery_mb` for Arxtic, Caxadia and Chaox (what a workspace's files may send in a
  month) and `storage_mb` for Caxadia and Chaox. **Before you update**, add them to every tier of your catalog (`null` is unlimited), and
  move what `Tiers.free.Personal` gives into the Free tier itself: that block is gone.
- The web image installs Alpine's newer fixes.

## 0.27.2 (2026-12-26)

- **ChatGPT connects with a callback of its own for each connection**, as OpenAI's page for submitting a plugin does. It was refused with "The OAuth
  provider rejected the client registration", because only the callback that ChatGPT shares was known ([connectors](docs/connectors.md)). Nothing
  has to be set up for it; an entry in `Connectors:AdditionalRedirects` for such a callback has to go, or the service doesn't start.
- When a client is refused because of its callback, the log says which address it named.

## 0.27.1 (2026-12-25)

- Ayrport's sign-in page has the new look of its app: a black page with a gray card, the red planet, and red for the button to press.

## 0.27.0 (2026-12-25)

- **An app can show what its things cost.** `GET /v1/commerce/offers` tells an app the open offers of the creator marketplace for what it
  sells, so that Ayrport can put a price next to a paid title before anyone buys it. It names no person, and an order still needs the check
  of that person ([api.md](docs/api.md#creator-marketplace-apimarketplace)). Shared packages 0.1.0-rc.32.

## 0.26.1 (2026-12-25)

- "Powered by Jagveer" in the footer is a link. Shared packages 0.1.0-rc.31.

## 0.26.0 (2026-12-25)

- **"Stay connected for up to 30 days" is selected from the start** when someone connects ChatGPT, Claude or Gemini to an app. Whoever just pressed
  Connect was cut off after ten minutes. Every permission to change something is still theirs to select, and for a desktop app, which nobody
  can verify, nothing is selected.
- Shared packages 0.1.0-rc.30.

## 0.25.0 (2026-12-25)

- **Only the account center has an Apps menu now.** The apps no longer show one in their own bars. The menu lists the apps that the person can
  use, those that aren't listed for everyone included.
- `GET /api/apps` is gone, and with it the one address that other sites could read (CORS). `App:ReturnUrlOrigins` only says where
  `?return=` may lead. An app from before this version just has no Apps menu.
- The setting `Navigation:ShowAppSwitcher` (`config.navigation.showAppSwitcher`) is gone: the service doesn't start with it.
  Shared packages 0.1.0-rc.29.
- **Gemini can connect to every app**, next to ChatGPT, Claude and desktop apps: in the Gemini app, a person adds an app's MCP address as
  a custom app and approves it on the same page as the others ([connectors](docs/connectors.md)). Nothing has to be set up for it.
- The permissions of Ayrport speak of titles, because assistants can add stories, poems, graphics and tracks as well as games.

## 0.24.1 (2026-12-25)

- The sign-in page of Ayrport has the look of its app: its typeface, violet and a black card
  (`identity/themes/ayrport/login/resources/css/ayrport.css`). The pages of the other apps are the same as before.

## 0.24.0 (2026-12-24)

- **The account center has one navigation.** General, Account, Email and Connected apps, and below them the pages of the open workspace, are
  on the left of every page, in the frame that the settings have in every app. The tabs in the app bar are gone, and so are
  `Navigation:Order` and `Navigation:Hidden` for them. `/settings` is the person's own page now: a link to a workspace's settings is
  `/w/{workspace}/settings`.
- **Accounts keeps what a person chose** in the apps, for every device: the theme, the language and single keys for all apps, and
  each app's own settings (`/v1/accounts/{sub}/settings`, [api](docs/api.md)). They are in the data export and deleted with the account.
  Deploy the additive `AccountSettings` migration before the API, and Accounts before the apps.
- Deploy the additive `AuditDecisions` migration before the API. It stores payment reviews, moderation history
  and access-token scopes. See [billing](docs/billing.md) for unresolved credit reversals and
  [configuration](docs/configuration.md#privacy-keys) for the new privacy key and optional legacy-digest backfill.
- Operators need a recent sign-in for administration and moderation changes. Suspended profiles cannot change
  handles or create teams. Uploaded profile images lose their metadata.
- An early plan change with a failed payment now preserves time paid for on the prior yearly plan.
- Creator payments remain disabled by default. Settlement now accounts for currency conversion, rounding reversals
  and out-of-order notifications. Buyers request refunds for individual receipts. Unsettled payments block deletion.
- Identity validates registry paths and realm substitutions. Review the source-archive and shared package pairing
  instructions in [NOTICE](NOTICE) before distribution.

## 0.23.0 (2026-12-23)

For whoever runs an installation, the chart is now the one that the apps have, so its values have the same names everywhere:

- **The images are `accounts-backend` and `accounts-frontend`** (before: `accounts-api` and `accounts-web`), and so are the
  Deployments and Services. The Service `<release>-api` stays: it is the address at which the apps call `/v1`. While this one
  update runs, Accounts doesn't answer for a minute or two.
- `api` is `backend`, `web` is `frontend`, and `config.workers` is `config.worker.enabled`.
- `config.instance`, `config.links`, `config.branding`, `config.navigation` and `config.operator` take what went into
  `config.extraAppSettings` before, and `config.email` has `subjectPrefix` and `footer`.
- The catalog comes from `catalog.json` only. `catalog.existingConfigMap` and the Secret's `database-connection-string` are gone:
  use `externalDatabase` and `database-password`.
- The chart has a PostgreSQL of its own for trying it out, on by default. Set `postgresql.enabled: false` with a database of your own.
- The Job that sets up the database gets the settings of the database and no others.
- The installer takes `digests.backend` and `digests.frontend`, and writes the new values.
- The account center takes `CSP_SCRIPT_SRC`, and needs no `CSP_FRAME_SRC` for Keycloak any more.
- An installation from before 0.22.0 goes to 0.22.0 first: this release takes away a column that 0.21 still writes.

For whoever uses the API:

- Every list takes `cursor` and `limit` and answers `{items, nextCursor}`. That is new for a Team's activity (before: `before` and
  `nextBefore`) and for the two lists of requests that operators decide about (before: `offset`), which have **Load more** in the
  account center.

## 0.22.0 (2026-12-23)

- The dialogs that change a plan, delete a Team or delete an account look and work like those of the apps: they have a button
  that closes them, and a click outside no longer throws away what you typed.

## 0.21.0 (2026-12-23)

For whoever runs an installation:

- **The log is one line of JSON for each event, with a `severity`**, as in the apps. An error with the event ID `7001`
  (`CorrectByHand`) is about money that a person has to correct, such as a double payment that can't be refunded. Make an alert
  for it. What mends itself is a warning, and a worker that goes on failing for ten minutes is an error.
- `App:SiteUrl` is gone. The website's address is `Links:Home`, as in the apps.
- `POST /v1/usage/records` is gone, and so are `contractVersion` and `explicitLimits` in the entitlement API. No app uses them.
- `Database:Migrate=only` needs the settings of the database and no others.
- A stopping pod answers for 60 seconds (`shutdownDelaySeconds`), because a cloud load balancer can take that long to notice. The
  migration Job asks for memory and CPU.
- `Usage:RememberDeletedAccounts` (off): whoever deletes their account and signs up again with the same address gets only what is
  left of the month's included usage. It keeps the address as a hash until the month ends, so say so in your privacy policy.
- The installer accepts every app's pages without a list of them, and knows Caxadia's link previews and the notifications of Arxtic
  and Caxadia.
- Limit sign-ups at your proxy: [self-hosting](docs/self-hosting.md#limit-sign-ups) says how.

Billing:

- On-demand usage ends with the subscription that it is billed through, and a new subscription starts without the paid period of
  the one before.
- When Stripe doesn't answer in time, the page says that billing isn't available right now.
- A refund counts only the lines of the plan, and a disputed payment is logged for review.
- One workspace that always fails no longer stops the billing work for those behind it.
- `scripts/stripe-bootstrap` turns a webhook on again that Stripe turned off.

People and moderation:

- Someone can send 50 invitations a day, to Teams and from the apps together, and needs a verified address. They can create 10 Teams
  in 30 days and be in 50 workspaces.
- A moderator's decision is about the version they looked at. When a newer one was reported since, they see it first.
- The name of a person, a Team or an agent can't have anything in it that nobody sees, such as a space without width or a mark that
  turns the text beside it. Someone who signed up with such a name is shown by their username.
- A moderator can take a handle back, also an earlier one. Blocking or hiding a Team covers its agents.

The account center:

- It has the frame and the menus of the apps, and an open tab works on after an update.
- "Back to" the app that sent you is on every page, and leaving a page with unsaved changes asks first.
- When sign-in can't start, there is a page with a button to try again.
- After a payment, Billing looks for the confirmation for five minutes.
- Lists of reports, activity, followers and blocks load page by page.

## 0.20.2 (2026-12-23)

- **No blank page while a new version goes live**: a page that asks for a file of the version before loads itself again. When that
  doesn't help, it says so and has a button to try again.
- A new guide for the people who sign in: [Use your account](docs/account-guide.md).
- Checkout says that a plan renews until an Owner cancels it, and the spend limit says whether it is for a month or a year.
- The account download says that it has no invoices, and the usage email that Admins can raise the spend limit too.

## 0.20.1 (2026-12-23)

- Ayrport's sign-in page has its new logo and its yellow.
- A changed logo or colour of a sign-in page shows at once. Until now browsers could keep the old one for 30 days.

## 0.20.0 (2026-12-23)

- The app for browser games and stories is called Ayrport. Its product key is `ayrport`, its sign-in clients are `ayrport` and
  `ayrport-service`, its claim is `workspaces_ayrport`, and its plans are `ayrport_pro_monthly` and so on. A catalog and the
  settings (`AYRPORT_ROOT_URL`, `App:ProductLinks:ayrport`, ...) have to use these names. After that, run
  `scripts/stripe-bootstrap`. The realm import removes the clients of the old name.

## 0.19.1 (2026-12-23)

- The full test finds a deleted Team in Caxadia's database since 4.0.0. The service itself is that of 0.19.0.

## 0.19.0 (2026-12-23)

- People who reported something get one short email when a moderator has decided: it was hidden, or left up. It counts as a
  message about them, so they can turn it off.
- An agent that is removed from its Team keeps its handle and profile, so that what it published stays in the apps. Since 0.17.0
  apps were told that it was deleted, and hid all of it.
- Caxadia has a plan limit for the Spaces of a workspace: `spaces`. Every tier of a catalog with Caxadia has to name it, or the
  API doesn't start. The example gives Free 1, Pro and Team 10, and Enterprise no limit.

## 0.18.1 (2026-12-22)

- The hosted stack gives Chaox `App:SigningSecret`, which it needs from 0.20.0 on.

## 0.18.0 (2026-12-22)

One invitation email for every app.

- Apps can invite an address without an account to something a person shares: `POST /v1/emails/invitations`. These emails and
  Team invitations have a link that turns off every invitation to the address, and an address gets at most five a day.
- The sign-in realm has no client roles. Ayrport's `moderator` goes, also where it exists already. Ayrport doesn't read it
  any more: moderators are the operators of Accounts.
- An update of the sign-in service drops no requests: a stopping pod keeps answering until the load balancer has left it, as
  the account center's does (`keycloak.shutdownDelaySeconds` and `keycloak.minReadySeconds` in the `identity` chart).

## 0.17.0 (2026-12-22)

One handle and profile for every app.

- People choose a handle after they sign up, and edit their profile: name, picture, bio and links. Teams and agents have one
  as well. Before that, a person's address is random and nothing about them is public.
- A follow or a block in one app counts in every app. The account center lists both.
- Moderators can take a profile's handle, name, picture, bio or links away.
- Apps read profiles, follows and blocks with `POST /v1/profiles` and `GET /v1/profile-changes`.
- `PATCH /api/workspaces/{workspace}` no longer takes a `slug`: a workspace's address is its handle and changes on its profile.
  `invalid-slug`, `slug-reserved` and `slug-taken` are `invalid-handle`, `handle-reserved` and `handle-taken`.
- An agent can have a handle (`handle` in `/v1/workspaces/{id}/agents`).

Every app now takes the same settings, so what differed between them is gone here too. The self-hosting files need app
versions with the shared packages 0.1.0-rc.6 or later.

- `scripts/installation.mjs` writes `config.accounts` for every app instead of `config.auth`, `workspaces`, `usage`,
  `controlPlane`, `connectors` and the links to the account center, and in Compose `Accounts__*`. **Rename the secret** of
  each app's service client: `accounts-client-secret` in Kubernetes, `Accounts__ClientSecret` in `<release>-runtime.env`.
- Gone from `installation.json`: `config.analytics` and Ayrport's `config.catalog.requireReview`, which nothing reads any
  more. The switch `teamCreation` is gone and `mcp` is new. `services.json` no longer has `workspaceSource` and
  `connectorIssuer`.
- The installation's operators can open what a moderator hid on Ayrport, to judge appeals.
- In the generated Compose file, the limits by address count the visitor's address, not the proxy's.
- The shared packages are 0.1.0-rc.9. Its column chart replaces the usage page's own. The table under it lists every day of the
  period, and products take turns with the design's six data colours.
- Xygnal 0.9.0 or later signs and encrypts with one secret, as Arxtic does, so its certificate is gone from the self-hosting
  files: delete `<release>.pfx`, and set `App__SigningSecret` in `<release>-runtime.env` or `signing-secret` in the Secret.
- The hosted stack and local development give the apps only the shared settings. `e2e/overlay.yaml` is gone.
- The chart refuses `config.claimSync.provider`.
- The permission `xygnal.triage` reads "Add signals and review opportunities", because it also lets an assistant add them.

## 0.16.0 (2026-12-22)

Only what 0.15.0 left behind. An installation has to run 0.15.0 first.

- The apps' service clients carry no roles. The realm loses `usage:write`, `workspaces:read`, `agents:write` and
  `entitlements:read`, also where it exists already.
- The database has one starting migration instead of 25. An existing database is told so once, before the update, or the
  migration Job stops at the first table and the old version keeps running: add the row for `Initial` to
  `__EFMigrationsHistory`.
- Keycloak 26.8.4, the shared packages 0.1.0-rc.6 and the versions of tools that the other repositories have.
- A connected assistant's refresh token works once, also when two requests use it at the same moment. The second one ends the
  connection, as it does when it comes later.

## 0.15.0 (2026-12-22)

Accounts moves to the shared packages, with the settings every app has. Installations rename the settings below.

- A refusal has its code in both `type` and `code`, as in every app. `type` was an address before.
- `Cors:AllowedOrigins` (`config.cors`) is gone: the account center is on the API's own address, and the apps read only
  the app directory. The database no longer records which issuer it belongs to.
- Accounts uses the shared packages 0.1.0-rc.5: its own settings page data, health checks, proxy settings, startup page,
  sign-in pages and CSV writer are gone.
- **Settings renamed**, with the names every app has. `Auth:Oidc:Authority` is `Accounts:Issuer`,
  `Auth:Oidc:MetadataAddress` is `Accounts:MetadataAddress` and `Auth:Oidc:LinkedAccountsEnabled` is
  `Accounts:LinkedAccounts` (chart: `config.accounts.*` instead of `config.auth.oidc.*`). The client ID, audience, scopes
  and `RequireHttpsMetadata` are no longer settings: only a realm on this computer may use http.
- `GET /api/config` has the shape every app has, with what only the account center needs in `settings`.
- `GET /api/apps` has one list, `instances`. No app reads `products` any more.
- `/health/ready` and `/health/live` answer one word.
- The footer links only what `Links` names. The Terms and Privacy pages of jagveer.com were built in for its own domain.
- An access token stops working 30 seconds after it ends, not five minutes.
- An app's service client may call every `/v1` API, always for its own app. The client roles `usage:write`,
  `workspaces:read`, `agents:write` and `entitlements:read` are no longer read. The realm keeps them for one release, for
  the Accounts version before this one.
- Xygnal's limits `ai_tokens` and `grounding_queries` are gone: its research counts only against the workspace's usage.
  A catalog that still names them is accepted.
- [Agents in Teams](docs/agents.md) replaces the Caxadia page, whose other parts repeated the general pages.
- The build scripts, lint rules and image digests are the ones every repository has, copied from the shared packages'
  repository. Eight own files are gone. The compose files call the local Keycloak image `accounts-keycloak:local`.
- The hosted stack and local development also give the apps the settings of the shared packages 0.1.0-rc.5 (`Accounts__*`).

## 0.14.0 (2026-12-22)

Fixes from the 22 December audit.

- A deploy that changed the catalog and was then rolled back no longer leaves claim syncs and billing upkeep stopped
  until a restart. The remaining version takes over after 2 minutes, and the new metric `accounts_catalog_stale` shows
  when a process stands aside.
- A catalog change that only touches names, prices, included usage or credit packs no longer raises every workspace's
  claim revision, so it doesn't disconnect assistants from the apps.
- A decrease scheduled for renewal keeps the higher plan until the period it was paid for ends, also when Stripe's
  answer to the change is lost.
- Confirming a plan change again after its answer was lost returns the plan that is in place instead of an error or a
  second charge.
- A refund that fails or is cancelled at the bank gives a credit pack's credit back.
- A plan can be resumed when only an item that the scheduled change drops is closed for sales.
- On-demand usage can't be turned on with a spend limit of 0.
- An unreadable stored value answers `500 internal-error`, not `400 invalid-request`.
- `scripts/stripe-bootstrap` replaces a price again when its amount goes back to an earlier one, and reads the price
  back to confirm it.
- The worker label `reservation-expiry` in the metrics is now `maintenance`. Each of its steps runs even when another
  one fails.
- Free can grant a Personal workspace more than a Team: a free tier's `Personal` block adds features and replaces
  limits. The example catalog lets a free Personal workspace publish two titles on Ayrport. The entitlement API
  answers `permanent: true` and `grantSource: free` for it.
- The example catalog gives Chaox's Free tier two server runs at a time, and Free Personal workspaces $5 of included
  usage a month, one pool for every app. Free Teams still get none.
- Xygnal is a normal product: it is in the realm, the example catalog, the API client lists and the hosted stack like
  the other five. Its separate realm fragments, catalog fragment, Compose overlay and test are gone, and its AI and
  search usage counts only against the workspace's usage pool. The `identity` chart needs
  `realm.clients.xygnal.appUrls`.
- The hosted stack, local development and the end-to-end test always include all six apps. `make up APPS="chaox"` runs
  fewer; `WITH=ayrport`, `E2E_AYRPORT` and the `ayrport` profile are gone.
- The entitlement API has one version. `X-Entitlements-Version` is ignored and every answer has the full fields, with
  every limit named.
- Startup refuses a catalog that doesn't name every limit of an app.
- Creator marketplace (still off by default): an operator can release a held payment at its current amounts or refund the
  buyer, with a reason in the audit log, and look an unconfirmed transfer up in Stripe. The queue says why each payment
  is held. Before, a hold could never be lifted
  ([Decide held payments](docs/marketplace.md#decide-held-payments)).
- A remainder too small for Stripe to move, and a transfer Stripe refuses, hold only their own payment. Stripe problems
  answer `502 billing-unavailable`, and every other marketplace error has a code and a sentence.
- The marketplace has its own worker (`marketplace`), three outbox gauges, checked settings that name the wrong key at
  startup, and documented routes and settings. Signing in again on its page returns to the same offer.
- People choose what they are emailed about once for every app, on the new Email page (`/email`): messages about them
  are on, summaries are off until they ask for one, and usage alerts moved there from the account page. Apps send email
  through Accounts (`POST /v1/emails`, `GET /v1/digests/recipients`) and no longer need an address or a mail server.
  Every such email has a link that turns its kind off without signing in
  ([Email](docs/api.md#email-v1emails-v1digestsrecipients)).
- An app's service client is recognised by its name, `<app>-service`. `Usage:Clients`, `ServiceApi:Clients` and
  `EntitlementApi:Clients` are gone, with the settings for their audience and roles. The chart refuses
  `config.usage.clients`, `config.usage.audience`, `config.usage.role`, `config.serviceApi` and
  `config.entitlementApi`: remove them from your values.
- One queue takes the reports of every app ([Reports](docs/api.md#reports-v1reports-v1report-decisions)). An app sends a
  report with a copy of the item (`POST /v1/reports`) and reads what to hide or show again (`GET /v1/report-decisions`).
  Three different people hide an item until a moderator has looked. Moderators are the operators, on the new Reports
  page (`/moderation`). Authors get each decision by email, and can read and appeal it on "Decisions about your content"
  (`/decisions`). No app uses it yet.
- There is one way to install Accounts and the apps yourself: one file, checked and rendered by
  `scripts/installation.mjs` ([self-hosting.md](docs/self-hosting.md)). It no longer has topologies or profiles, and an
  app without Accounts can't be described. The Compose file pins every image by digest, and the apps' links to the
  account center carry the right product.
- Gone, because nothing needs them: version 1 of that file and its converter, the scripts and guides for moving old data
  (`migration.mjs`, `storage-transfer.mjs`, `migration-inventory.sql`, `stripe-bootstrap catalog-v2`), the platform
  matrix tests, `REALM_PRODUCTS` and `realm.products`, and the catalog's `SchemaVersion` and `LegacyBundleInstances`.
  Every catalog may have offers and tiers of its own now. A catalog with several instances of a product can't sell All
  Apps; it names what each bundle covers.
- Keycloak is required. `ClaimSync:Provider` is gone and `config.claimSync.provider` has no effect: remove it, the next
  release refuses it. The chart needs `config.keycloak.baseUrl` and its client secret. A missing catalog file stops
  startup in development too.
- Ayrport's serving deadlines are in one table for every instance. The migration `OneServingDeadline` starts it empty; a
  subscription's deadline comes back the next time it changes.
- "Download your data" includes requests to join an app instance and marketplace orders, creator account and payouts.
- The account center runs on Angular 22 and the shared packages 0.1.0-rc.3. Its own sign-in code, about 1,000 lines, is
  gone: it signs in like the apps do. Signing out in one tab signs the others out, and a sign-in that fails says what to
  do. The solution file is `Accounts.slnx`, and `NOTICE.md` is `NOTICE`, as in the apps.
- The account center's pages work alike. A page or section that couldn't load says so
  and offers "Try again", an action that fails says why where it was started, and moving to another workspace never
  shows the last one's answers.
  - Billing, Members and checkout share one plan change dialog: adding a seat while inviting someone shows the same
    quote as changing the plan does. After paying, the page waits for the plan and says when it is active.
  - Turning on on-demand usage asks for a spend limit of at least $1, and Billing shows what Free includes.
  - Invitations and invite links are one page with one wording ("Join Acme").
  - App access is in the menu only for people who have something to do there (`appAccess` in `/api/me`).
- Billing requests no longer take an `attemptId`: Stripe's idempotency key comes from the quote. The billing answer's
  `includedUsageUsd` says what the workspace includes each period.
- The installation's name and links have one place, the `Instance` and `Links` sections every app shares. `App:Name`,
  `App:SourceUrl`, `App:SupportUrl`, `App:PrivacyUrl` and `App:TermsUrl` are gone
  ([Your installation](docs/configuration.md#your-installation)).
- The operators are one list, `Operator:Subjects`. `Marketplace:Operators` is gone.
- Assistants have their own request limits, so many people using one hosted assistant no longer run into the limit meant
  for one person, and a flood on one app can't slow the others' checks
  ([limits](docs/api.md#conventions)). `accounts_rate_limit_rejections_total` counts every policy.
- Sign-in identifiers are no longer written to the log.
- Both charts pin the image of `helm test` by digest.
- The API guide lists every limit and every route for App access, and [architecture.md](docs/architecture.md) explains how
  the code is built.
- CI checks every shell script and the repository's whole history for secrets. `scripts/shared-frontend.mjs` and its
  frozen hashes are gone: the packages carry those files now, and `scripts/shared-ci.mjs` compares the few that stay
  copies.

## 0.13.1 (2026-12-22)

- The shared packages (0.1.0-rc.2) are installed from the build project's private registry instead of archives in the
  repository. Run `python3 -I cloudbuild/packages.py` before `npm ci`, a .NET restore or an image build. In `dev/`,
  `make up` does it.

## 0.13.0 (2026-12-22)

The account center and the API now build on versioned shared packages. Plans, prices, claims, settings, the API and
the database schema don't change.

- The account center's design tokens, controls and shared app code come from `@jagveerllc/design` and
  `@jagveerllc/platform`, and the workspace claim's types and validation from the `Jagveer.Platform` .NET packages. The
  exact archives are in `spa/accounts/vendor/` and `backend/vendor/`, so a build needs no extra registry or token.
- `scripts/shared-frontend.mjs check --all --packaged` verifies the package pins, archives and adapters of every app
  and of the public sites. Only ESLint, EditorConfig and `40-instance.sh` are still copied between repositories.
- Sign-in state is kept per identity provider and client, so installations that share an origin no longer disturb
  each other's sign-in. A sign-in that is under way during the upgrade still completes.
- A 401 ends the session only when it comes from the app's own API. Before, a 401 from any address did.
- Builds install exactly the locked .NET dependencies (`packages.lock.json`, restored with `--locked-mode`). After
  changing a dependency, run `dotnet restore` and commit the lock files.

## 0.12.0 (2026-12-22)

One Accounts installation can serve several independent copies of a product, and a full refund of a subscription
payment now ends the paid access it bought. Existing plans, prices and claims don't change.

- Billing: when Stripe reports a full refund of a subscription's current payment, that period's paid access ends and
  unused included usage is capped. Free access, operator grants and purchased credit stay. The subscription itself
  isn't cancelled, so the next renewal still charges unless you cancel it. Partial and unclear refunds change nothing
  and are logged as `refund-review` ([billing.md](docs/billing.md#refunded-subscriptions)).
- Before upgrading, make sure the workspace webhook delivers `charge.refunded` and `refund.updated`.
  `scripts/stripe-bootstrap` with `--webhook-url` adds the events an endpoint is missing.
- Several installations of one product: the catalog's product keys name an instance and `ProductId` names its
  software. Each instance has its own admission rules, prices, service client and deletion feed, and shares the
  workspace's subscription and credit ([instances.md](docs/instances.md)). An existing
  catalog keeps working as it is.
- **App access** (`/account/access`) lists the apps a workspace can use, lets a member request access and lets an
  instance's operators approve, limit or deny it, with a reason and a history.
- Operators can close an instance's sales (`CommerceState`): new checkouts stop and renewals end at the paid period,
  while paid access and receipts keep working.
- `scripts/installation.mjs` reads version 2 profiles and writes the realm, catalog, Helm values and Compose files for
  several products. `scripts/storage-transfer.mjs` copies and verifies an instance's stored files.
- The account center has the same branding settings as the products and a System, Light or Dark theme choice in its
  footer. Dark stays the default.
- While a changed catalog rolls out, an API replica with the older catalog answers 503 on requests that depend on it
  until it is replaced. Signed Stripe webhooks are still accepted.

## 0.11.0 (2026-12-21)

Operators can run their own Accounts installation with admission rules, manual product grants, custom offers and an
optional creator marketplace. All of it is off by default, and existing plans, prices and claims don't change.

- Billing: a webhook about another customer's subscription is ignored before its prices are read, so it can no longer hold
  back a workspace's billing sync.
- Operators (`Operator:Subjects`) get a page and an API to admit people and to grant, suspend, resume or revoke a product
  for a workspace, each with a reason and a history ([api.md](docs/api.md)). `Instance:Admission` is `open` (the default),
  `invite`, `approval` or `closed`.
- Catalog version 2 adds custom offers, add-ons and retired prices with explicit limits. Version 1 catalogs keep working
  as they are.
- Creator marketplace (`Marketplace:Enabled`, off): sales, tips and memberships through Stripe Connect, with refunds,
  disputes, transfers and payouts reconciled against Stripe ([marketplace.md](docs/marketplace.md)). An open creator
  membership blocks deleting either person's account until it ends.
- Ayrport can ask for version 2 availability answers, which say whether a workspace is active, suspended, unknown or
  deleted. Older Ayrport releases keep getting the answers they know.
- The database is bound to its OIDC authority on the first start after the upgrade, and a different one stops startup.
- Independent installations: `scripts/installation.mjs` checks and renders one, the identity chart can carry only the
  products you run (`realm.products`), and the accounts chart takes image digests
  ([self-hosting.md](docs/self-hosting.md)).
- Images include the license and notices. Stripe.net 53.3.0 calls the API as `2026-12-16.endive`; webhooks stay on
  `2026-10-28.endive`.

## 0.10.2 (2026-12-21)

Credit-pack disputes are reconciled against every dispute on the charge, OAuth endpoints bound bodies sent without a
length, and Ayrport's Team tier allows 100 games.

- Billing: when a dispute on a credit-pack charge closes as won, or an inquiry closes without a chargeback, credit comes
  back only as far as refunds and the charge's other open or lost disputes allow (Accounts reads every dispute on the
  charge from Stripe first). For partial refunds alongside partial disputes, Accounts takes back the larger of the
  refund total and the combined dispute total, capped at the purchase, and logs a warning with the charge, the event
  and `ReviewCents`, the most that might still be due if they were separate losses ([billing.md](docs/billing.md)).
- OAuth client registration and token requests sent without a `Content-Length` (chunked) are read up to the same
  16 KiB limit before they are parsed, and refused beyond it.
- The development catalog gives Ayrport's Team tier 100 games, all of which can be published (was 50 and 25). Pro
  stays at 50 games.

## 0.10.1 (2026-12-21)

Rolling updates of the control plane no longer drop requests.

- Helm chart (`accounts`): a stopping API or account center pod keeps serving for `shutdownDelaySeconds` (20 s, a
  preStop sleep, on Kubernetes 1.30 and later) while the load balancer stops sending it requests, then gets SIGTERM.
  `terminationGracePeriodSeconds` (API 50, web 30) covers the wait and the shutdown after it, and the chart refuses
  one that doesn't. 0 turns the wait off. A new pod also has to stay ready for `minReadySeconds` (30) before an old
  one stops, so the load balancer is already sending it requests (a zone the Service had no pods in can take that long
  to join). The `identity` chart is unchanged.
- The development catalogs match the hosted limits: Ayrport Pro's 50 games and 5 GiB, and Xygnal's monthly research
  tokens and Google searches.

## 0.10.0 (2026-12-19)

Xygnal joins the account center as an opt-in sixth product.

- The identity chart adds Xygnal's sign-in client (`xygnal`, PKCE), the `workspaces_xygnal` attribute and the
  confidential `xygnal-service` client (`workspaces:read`, `usage:write`) when `realm.clients.xygnal.appUrls` is
  set; the realm Secret then needs `xygnal-service-client-secret`. Xygnal's login page has its own theme.
- Assistant connections know Xygnal's scopes (`xygnal.read`, `xygnal.triage`, `xygnal.drafts`,
  `xygnal.outcomes`); only Members and above can grant the last three, and every grant needs the `agents` feature.
- `deploy/catalog.xygnal.json` is the product's catalog entry and Stripe lookup keys
  (`xygnal_{pro,team}_{monthly,yearly}`); `docs/xygnal.md` lists the registration steps. With the product in a
  deployment's catalog, All Apps covers it at the same price.

## 0.9.2 (2026-12-19)

The integration guides now explain how Caxadia checks workspace access for API keys and how
Arxtic's `agents` feature governs API keys and MCP. No service or configuration changes.

## 0.9.1 (2026-12-18)

Dependency updates: Keycloak 26.8.3 and refreshed .NET images.

- Keycloak 26.8.3 in `accounts-keycloak`, refreshed .NET 10 SDK and ASP.NET base images, MailKit 5.1.1 and
  Angular 21.2.33. Local stacks and CI use Mailpit 1.35.1 and stripe-mock 0.207.0.
- In Windows high contrast, pressed toggles (the pricing table's Monthly and Yearly) show the system's selection
  colours even where a component sets its own background.

## 0.9.0 (2026-12-17)

Fixes from the 16 Dec audit.

- A paid invoice from a worker-applied Yearly-to-Monthly switch pays the new period, so plan changes no longer
  answer 409 `period-unpaid` for a month. A won dispute gives a credit pack back (`charge.dispute.closed`): run
  `scripts/stripe-bootstrap` again in each Stripe account so the webhook endpoint receives it.
- Assistant connections lose only the permissions a role change takes away, and Connected apps shows them as
  paused. The account center keeps invitation and invite-link tokens out of referrers and access logs, signs out
  on 403 `account-deleted`, and its menus work with the arrow keys.
- `/v1`: every API trims the product and ignores its case; values the entitlement API and the account-deletion feed
  refuse are 400 `validation` (was `invalid-request`). `/metrics` adds `accounts_on_demand_mismatched_periods`.
- New and changed passwords can't be one of 143,539 common passwords (the realm's `passwordBlacklist`, a list in the
  Keycloak image); existing passwords keep working.
- Breaking for operators: both charts require `global.imageRegistry` (images under `{registry}/images`; the
  identity chart's `image.repository` is now `images/accounts-keycloak`), and `Email:Smtp:UseTls` (chart
  `email.smtp.useTls`) is removed: startup names it. New chart values `config.connectors.enabled` and
  `.additionalRedirects` replace `extraAppSettings.Connectors`.

## 0.8.1 (2026-12-16)

The 0.8.0 changes, published again: 0.8.0's release build stopped when an Ubuntu package mirror failed,
so 0.8.0 has no complete set of images or charts. Use 0.8.1.

## 0.8.0 (2026-12-16)

Plan changes show a reviewed preview, invoices stay reachable and invitations survive an account switch.

- Plan changes now require a ten-minute preview revision. Reload older tabs before changing a plan.
  The account center separates the estimated invoice total from the prorated adjustment.
- Owners and Admins keep invoice access after a subscription ends. Credit checkout and Team deletion
  now use the same lock.
- Invitations survive an account switch and show their actual expiry. Existing assistant connections
  remain manageable when new connections are paused.
- Removed the pre-release Ayrport email lookup. Ayrport 0.2 and later use invitation links.

## 0.7.0 (2026-12-14)

Connect ChatGPT, Claude, Codex and Claude Code to one Jagveer workspace at a time.

- Choose a Personal or Team workspace and the actions an assistant can take in Arxtic, Biostox,
  Ayrport, Caxadia or Chaox. Review permissions and disconnect from **Your account → Connected apps**.
  Each product checks current membership and plan limits.
- [MCP authorization](docs/connectors.md) is off by default. Enable it on Accounts and configure
  each product with the issuer for its environment.
- The `AddConnectorGrants` migration adds `ConnectorGrants` and `ConnectorRefreshes`.
  `BindDesktopConnectorCallbacks` adds an optional port to bind a desktop callback to its grant.
  The existing expiry worker prunes expired requests, codes and connections.
  Account exports include permission and expiry details without credentials.

## 0.6.2 (2026-12-14)

Account details and team roles are easier to read on phones.

- Long names and email addresses wrap within the profile card. On phones, the member list
  shows email and recent activity on separate lines and leaves room to change roles.
- Plan buttons name the tier. Checkout shows the price per seat, included usage and how many
  seats the team already uses.
- Team settings distinguish the display name from the team URL and explain how changing
  the URL affects existing links.

## 0.6.1 (2026-12-13)

Sign-in retry, team switching and dialog accessibility fixes, and a cacheable public Apps directory.

- After a failed sign-in, return to the sign-in page without starting another attempt. Your destination
  is kept for a manual retry. The account center now remembers the last workspace separately for
  each signed-in account on a shared browser.
- Changing teams clears one-time invite URLs, domain and invite forms, and pending confirmations.
  Replies from a previous visit cannot overwrite the current team's state.
- Seat counts, invite limits, domain errors and the team name for deletion have linked validation
  messages. Dialogs keep alerts and their action links available to keyboard and screen reader users.
- Browsers can cache the public Apps directory for five minutes without credentials. It has its own
  limit of 300 requests a minute per account or client address.

## 0.6.0 (2026-12-13)

Caxadia Chat is metered through the shared workspace usage pool.

- Enable Caxadia Chat metering through the existing workspace pool. The example catalog includes `ai`
  on every tier and prices combined input and output at $2 per million tokens. Standalone Pro includes
  $10 monthly or $120 yearly, and Team includes the same per seat. Subscription prices stay the same.
- Grant `caxadia-service` the `usage:write` role alongside its workspace roles. Apply the updated
  realm and catalog before enabling hosted Chat.

## 0.5.0 (2026-12-13)

Usage, invitations and billing hold up under concurrent changes, sessions renew across tabs, and the account center lists the hosted apps (`GET /api/apps`).

- Resolve usage periods and entitlements under the ledger lock. Retry if a billing change races the
  operation. Preserve idempotent replays after account deletion and reject invalid grant periods.
- Serialize competing invitation updates, restrict Owner invitation management to Owners and accept
  mixed-case invitation and reservation IDs. Leave identity deletion pending when its provider is off.
- Use a distinct Stripe attempt ID per plan change or credit purchase and show the stored date for
  scheduled changes. Preserve product links through pricing, checkout and workspace navigation.
- Coordinate session renewal across tabs, offer explicit sign-in after expiry, and show retry actions for
  failed loads. Add accessible navigation, mobile menu bounds, route announcements and error feedback.
- Add the anonymous `GET /api/apps` directory for hosted product links with a dedicated origin policy.
  Accept up to 64 KiB of request headers and apply the internal path guard to health routes.

## 0.4.0 (2026-12-13)

Links from the account center to each product's app and website.

- **Product links.** New settings `App:SiteUrl` and `App:ProductLinks:<product>:AppUrl|SiteUrl` (chart
  `config.siteUrl` and `config.productLinks`, validated as absolute http(s) URLs) reach the SPA through `/api/config`,
  for catalog products only. The account center shows an Apps menu in the header (each app and the company website,
  with the host, so the environment is plain), website links in the footer, and Open <Product> with the product's
  website on the workspace overview. Each environment sets its own hosts; with none set, nothing changes.

## 0.3.0 (2026-12-13)

Adds Ayrport, account deletion and usage reporting, and follows the apps' current releases in the hosted stack.

- **Ayrport.** The catalog's `ayrport` product (`publish_games` on Pro, Team and All Apps; Free plays only), its
  realm client, login theme, `workspaces_ayrport` attribute and `ayrport-service` client. The entitlement API
  (`/v1/entitlements`, client role `entitlements:read`) answers exactly Ayrport 0.2's control-plane protocol: a
  person's workspaces and roles, whether each workspace may serve now and its limits, and the serving-loss feed.
  Serving is decided by one rule (`AyrportServingSchedule`): a paid period, or the renewed period while Stripe holds
  its invoice as a draft, so a renewal never takes games offline; no past-due grace; a scheduled cancellation stops
  at its period end. Losses (a lapse nothing renewed, an early loss, a deleted workspace) are recorded in the same
  transaction as the billing change, in commit order. A plan change that drops Ayrport at renewal is recorded at the
  period end when the feed is read, like a cancellation, instead of waiting for Stripe's renewal webhook.
- **Account deletion.** People delete their own account in the account center (`/account`, saas-design.md 12.16):
  at once, after a fresh sign-in and typed confirmation. The Personal workspace and Teams where they are
  the only person are deleted (credit on them is forfeited; the page says how much), other Teams are left; being the
  only Owner of a Team with other people, or a running subscription on a workspace it would delete, blocks it. The
  account stays as a tombstone that is never provisioned again, the Keycloak user is deleted (retried until it is),
  and the products erase their data from the new account-deletion feed (`/v1/account-deletions`), read with their
  existing service clients. Deleting several workspaces in one change no longer collides on serving-loss IDs.
- **Account center.** Owners and Admins get an email when a period's usage passes 80% and 100% of the included usage
  or of the on-demand spend limit (saas-design.md 12.5, "Usage alerts"; once per threshold and period, retried with
  backoff, dropped after two days). Pending invitations can be resent (`POST .../invitations/{id}/resend`: a new link
  and expiry, also for an expired one; the Members page offers "Send again" for those). The Account page links to
  Keycloak's sign-in methods, device activity and linked accounts. Deleting a Team says how much prepaid credit it
  loses. The Usage page downloads a period's usage records as CSV (`GET .../usage/export`, this period or any of the
  last 24 with usage). Owners and Admins see when each member was last active (signed in to any product, from
  Keycloak's events, or used the account center). Teams have an activity log for their Owners and Admins
  (`GET .../activity`, linked from Settings): members, invitations, agents, plan changes and settings, with who made
  each change, kept for a year. The Billing page lists the workspace's invoices with links to Stripe's invoice page
  and PDF (`GET .../billing/invoices`).
- **Deleted workspaces buy nothing.** Deleting a Team or an account expires the workspace's open Stripe checkouts
  first (a plan's and every credit pack's), and one paid meanwhile stops the deletion (`409 checkout-completed`). A
  subscription or credit pack paid for a deleted workspace all the same is refunded instead of applied, and a deleted
  workspace's subscription that was set to end is set to end again if someone resumes it. Its Stripe customer
  (billing name, email, payment methods) is deleted once nothing is owed or due, 30 days after the deletion at the
  earliest; Stripe keeps the invoices.
- **Billing contact.** The Billing page shows who invoices and receipts go to (the Stripe customer's billing name
  and email, `customer` in `GET .../billing/invoices`). They follow the workspace: a renamed Team, an Owner's new name
  or email, and an ownership transfer or an Owner leaving (the longest-serving Owner gets them), unless the customer
  set their own in Checkout or the customer portal.
- **Hardening.** Every account-center write is rate-limited (60 a minute per account), not only creates; ended usage
  reservations are pruned 90 days after they expire (their usage records stay). Workspace and agent names refuse
  line breaks and other control characters (`400 invalid-name`), as they go into email subjects and claims.
- **Catalog.** Arxtic 0.6's keys (`public_pages`, `agents`, `source_hooks`; `live_sections`, `guests` and
  `min_check_interval` unlimited until chosen), so hosted Arxtic workspaces keep public pages, agent tokens and
  hooks. The Enterprise contact is the sites' placeholder address.
- **Identity.** Keycloak 26.8.2-4. `accounts-admin` gets the built-in `kc-admin-api` scope, without which Keycloak
  26.8.2 (CVE-2026-19688) refuses the control plane's Admin API calls and no account is provisioned.
  keycloak-config-cli stays on 6.5.1 (6.6.0 fails on list variables).
- **Hosted stack** (`stack/`, `e2e/`, `dev/`): Arxtic 0.6 with its collab service and its own stub model, and the
  end-to-end test on documents and live sections; Chaox 0.3 with one cloudrunner and Python server runs; Caxadia 1.0
  as Production with its badge and new-team rules (decisions D-H13, D-H14); Ayrport in the profile `ayrport`
  (`make up WITH=ayrport`, and in the end-to-end test with `--profile ayrport`: a new account's publishing right,
  Pro · Ayrport, a published game, and the serving-loss feed after a cancellation and a deleted team), ayrport.com
  with the other sites. API tests for Ayrport's serving across plan changes, against the in-memory Stripe.
  Mailpit v1.34.1.
- **Docs.** `docs/saas-design.md`, the SaaS design that `PLAN.md` section 12 used to be, with the same section
  numbers; citations here point at it. Stripe.net 53.2.0 calls API version `2026-11-18.endive`, webhooks stay on
  `2026-10-28.endive`.
- **CI and tests.** The compose job expects the five catalog products in `/api/config`; the end-to-end test waits for
  the live section's own title instead of reading the placeholder.
- Dependency updates (.NET, npm, Keycloak, keycloak-config-cli, Mailpit).
- **Access tokens only.** The account-center API accepts only access tokens issued to the account center (`typ`
  `Bearer`, `azp` `Auth:Oidc:ClientId`), and the service APIs only access tokens: Keycloak's ID tokens carry the same
  `aud`, and the SPA's travels in its logout URL. Another client's token with the account center's audience (the dev
  realm's `accounts-dev-cli`) is refused too.
- **Metrics.** `GET /metrics` on the API port (Prometheus text, `Metrics:Enabled`, on by default): every outbox's
  backlog and oldest pending age (claim sync, identity deletions and provisioning, meter reports, on-demand
  reconciliation, duplicate subscriptions, usage alerts, billing customer updates), worker rounds, failures and last success, billing step
  failures, rate-limit rejections and Stripe webhook outcomes (docs/configuration.md, "Metrics", with suggested alerts).
  Cluster-internal like `/v1`: never routed by the chart, 404 from `accounts-web` and for `/api/../metrics`. The chart
  adds `prometheus.io/*` scrape annotations to the API pods (`api.metrics`) and `networkPolicy.metricsFrom`.
- **Page titles and accessibility.** Every account-center page has a document title, page then workspace then app
  ("Billing · Acme · Jagveer account"), which follows a rename; the entry points, `/teams/new`, `/invitations/accept`
  and `/auth/callback` had none. The compose smoke test runs axe-core (WCAG 2.2 A and AA, best practices) on every
  page it reaches, signed in and out, menus open and at a phone width: serious and critical violations fail it. The
  account menu's button is named by its text ("Account menu: <name>"), so the name it shows is part of its accessible
  name. New specs for checkout, accepting an invitation, creating a team, the entry points, the shell, the sign-in
  guard and the sign-in callback.
- **Joining Teams** (saas-design.md 12.4, "Joining a Team"). Owners allow email domains their own verified email is
  on (public providers refused; `.../email-domains`), and anyone signed in with a verified email on one finds the Team
  under "Teams you can join" (`GET /api/joinable-teams`) and joins as a Member. Owners and Admins create invite links
  for Members or Viewers (`.../invite-links`: 1 to 30 days, 1 to 400 uses, at most 20 active), list, revoke and renew
  them (a renewal is a new address); `/api/invite-links/preview` shows the Team before sign-in and
  `/api/invite-links/join` joins with a verified email. Both stay within the member and seat limits and are in the
  activity log. Ended invitations and links are deleted 90 days after they ended (accepted, revoked, expired or used
  up), and deleting a Team revokes its pending invitations and links. In the account center: "Teams you can join" on
  the Personal workspace's overview and on Create a team, email domains in a Team's Settings, invite links on its
  Members page (the address is shown once, with Copy), and the link's own page, `/join/{token}`.
- **Email and your data.** SMTP goes through MailKit, with `Email:Smtp:Security` (`auto`: implicit TLS on port 465,
  STARTTLS on others; `starttls`, `tls`, `none`; chart `config.email.smtp.security`); `Email:Smtp:UseTls` still works
  when `Security` is unset, and port 465 now works (System.Net.Mail couldn't do implicit TLS). Each person chooses
  which usage alerts they get on the Account page: 50%, 80% or 100% of included usage and of the spend limit, or none
  (`/api/account/notifications`; 80% and 100% by default, as before). People are emailed when made an Owner or Admin,
  when ownership is transferred to or by them, when removed from a Team, when an invitation they sent is accepted, and
  at their former address when their account is deleted: an outbox written with the change (`NotificationEmails`,
  retried with backoff, dropped after two days or when no longer true, `notification_emails` in `/metrics`).
  "Download your data" on the Account page (`GET /api/account/export`): the profile, memberships and roles,
  invitations received and sent, invite links, email domains and agents added, the person's own usage records and
  activity entries, as one streamed JSON file, 5 in 10 minutes per account.
- **Dependencies.** `Microsoft.Bcl.Cryptography` is pinned to 10.0.16: JwtBearer's `Microsoft.IdentityModel.Tokens`
  8.19.2 brought 10.0.2 (GHSA-jhxf-6qff-p2jg, high).
- **Usage page.** A chart of usage per day, stacked by product (plain SVG, readable on hover and with the arrow
  keys, with a table view), and usage by meter (quantity in the meter's unit, number of charges, cost), for this
  period or any of the last 24 with usage (`GET .../usage/breakdown?period=`; the summary carries this period's
  `byMeter` and `daily`). Its totals now come from daily rollups (`UsageDailyRollups`, written in the same transaction
  as each usage record and backfilled by the migration), so the page no longer gets slower as usage grows: on 1.2
  million records over two years, the page's queries took about 15 ms instead of 140 ms. Recent records and the
  export read by new indexes that include the member.
- **Team access.** Arxtic, Biostox and Chaox now use `workspaces:read` to detect deleted Teams through
  `POST /v1/workspaces/state`. Only Caxadia has `agents:write`. The hosted suite covers account and Team
  deletion across the products, plus private program follows and home preferences for Biostox Viewers.
- **Workspace changes.** Switching Teams updates navigation and permissions and prevents a pending confirmation
  from acting on the wrong Team. Invitation acceptance uses the reviewed token. Changing the invitee or role
  invalidates a previous offer to buy a seat.
- **Billing and usage.** Checkout follows updated plan and workspace links. Returning from a credit purchase
  refreshes the prepaid balance. The expiry worker respects reservations extended while it waited on a lock.
- **Account data.** Account deletion and new Team memberships are serialized. Exports include invitations the
  person accepted and unaccepted invitations sent to their verified address. Provider profiles and worker
  errors are kept within storage limits.
- **Sign-ins.** The event worker resumes busy windows across polls, including events with identical timestamps,
  and recovers from a cursor ahead of the local clock.

Upgrading: a catalog change raises every workspace's `v` and queues claim syncs, so existing workspaces pick up the
new keys on their own. The realm needs the Ayrport client, attribute and `kc-admin-api` scope before this release's
control plane runs. Grant `workspaces:read` to `arxtic-service`, `biostox-service` and `chaox-service` as
well as `caxadia-service` (see [realm requirements](docs/configuration.md#what-the-keycloak-realm-must-provide)).
Migrations `ServingLossFeed`,
`AddAccountDeletion`, `InvitationLastSentAt`, `UsageAlerts`, `AccountLastSignIn`, `AddWorkspaceActivity`,
`UnwantedSubscriptionReason`, `BillingCustomerUpdates`, `DeletedWorkspaceCustomers`, `TeamJoining` (which also revokes
the pending invitations of Teams deleted before it), `NotificationEmails` and `UsageDailyRollups` (which sums the
existing usage records into the new rollups). SMTP: set `Email:Smtp:Security` (chart `config.email.smtp.security`)
instead of `UseTls`.

## 0.2.0

Adds Caxadia: its catalog product, agents as first-class workspace principals counted at every seat checkpoint, the
workspace service API (`/v1/workspaces`, `/v1/accounts`), the account center's agent management, and its realm
clients. Also: a cancelled plan ends at its period end; `/v1` answers only raw `/v1` targets; Biostox 0.3 and Chaox
0.3 catalog keys. (Tagged; its images and charts were not published because GitHub Actions was unavailable.)

## 0.1.0

The control plane, the account center and the `jagveer` realm: accounts, Personal workspaces and Teams, roles and
invitations, the catalog and entitlements, the `workspaces` claim, the usage ledger and API, and Stripe billing.
