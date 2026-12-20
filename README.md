# Gatevio

Traffic measurement platform. Classified counts, surrogate safety analytics, verified
out-of-home impressions and parking behaviour — measured at the edge, sold as data and reports.

Built on [MachineCanSee](https://machinecansee.com/) edge vision, the same computer-vision core
behind [GateGuardX](https://gateguardx.com/).

**[gatevio.com](https://gatevio.com/)** — the public site, served from this repository by GitHub Pages.

---

## Two rules the product is built around

These are enforced by the schema, not by configuration:

1. **No enforcement.** There is no violation, citation, fine, penalty or payment entity
   anywhere in the data model, the API or the reports. Gatevio measures; it never charges
   the public.
2. **No licence plates.** Counting and classifying needs no identity, so none is kept.
   Where continuity is genuinely required — knowing a parked vehicle has left — the edge
   emits a salted, rotating token that cannot be reversed to a plate.

Both are written at the top of [`Entities.cs`](src/Gatevio.Web/Data/Entities.cs) as the
first thing anyone touching the model reads.

## What it measures

| Line | Buyer | Typically funded by |
|---|---|---|
| Continuous counts | Cities, counties, MPOs | Operating budget, safety programmes |
| Safety analytics | Cities, state DOTs | Safety grants, Vision Zero |
| Active modes | Cities, MPOs | Active-transport funding |
| Before / after studies | Any public buyer | Grant reporting conditions |
| Audience measurement | Out-of-home media owners | Commercial, per screen |
| Parking analytics | Property owners, operators | Commercial, per lot |

## Published accuracy

Every vendor in this market quotes an accuracy figure. Almost none states the
method, the sample size or the error band, and no independent head-to-head
benchmark exists — so a buyer comparing two systems is comparing two
self-reported numbers. Gatevio treats that as the product's defensible
difference rather than a disclosure problem.

A **validation run** is a window at one site for which an independent human
count exists. Each run records who produced the ground truth, by what method
(manual video review, field observer, or a parallel instrument), and the
hand-counted total per road-user class next to what Gatevio reported.

From those runs the platform publishes, per site and per class: signed bias,
mean absolute error, and a 95% band of 1.96 standard deviations of the per-run
relative error. Three rules keep the figures honest:

- A class with fewer than three runs gets **no band at all**, not an estimated
  one. The UI prints "too few runs"; the API returns `band95: null`.
- A class the observer never saw is **excluded**, not scored as a perfect match.
- A mixed-class total only carries a band when classes that have one cover at
  least 80% of its volume, and the band is their volume-weighted mean — not a
  sum in quadrature, which would assume errors at one site are independent of
  each other when they share weather, light and occlusion.

`/accuracy` shows this for the signed-in customer's sites, including the ones
with no validation at all. `GET /v1/sites/{id}/accuracy` returns the full record
to API customers, and the summary rides on every measurement response — see
*Provenance on every API response* below, which is where it actually does its
work.

## The count report, as a file

The reports page showed these figures on screen and the active-modes tab said it
was *"built for grant reporting"* — which a web page is not. A grant report is
attached to a submission. The only document this product produced was the evidence
pack, and that is tied to a study, so the recurring deliverable of a traffic data
contract — *here is what we measured this month* — could only leave the building
as a screenshot.

`/download/sites/{id}/counts.html` and `.csv` produce it for any period, defaulting
to the last 30 complete local days. The period never includes the day in progress:
a partial final day in the daily table reads as a collapse in traffic.

**Everything built before this has to appear here, because this is the document
that actually goes out.** A report that quotes the total and drops the coverage,
the detector and the band would undo twelve features at the moment the data
leaves, and whatever it dropped is the one thing nobody downstream could
reconstruct. So each report carries, caveats first:

- days in the totals against days in the period, and why any are missing
- which detector took the figures, and since when
- validation runs, and **no band at all** where the runs measured an earlier model
- the per-class error band, including the honestly wide ones (motorcycles ±17.3%)
- the AADT where one exists, and otherwise the sentence *"must not be entered as
  AADT on a submission"* with the date it becomes available

The CSV carries the same days as the document, excluded days included nowhere, so
the arithmetic in the report can be checked against the rows it came from.

`DocumentShell` was extracted at the same time. A stylesheet copied into two
generators drifts — one gets a fix, the other keeps the bug, and a customer with
both open sees two documents that claim one origin and do not look like it. It is
also where the two standing statements live (no plates, no enforcement), so
neither document can be produced without them.

## Annual average, or a date instead of one

AADT is the number on the submission, the impact study and the grant application
— and the one the counting trade is loosest with. The usual product is a two-week
count multiplied by day-of-week and seasonal factors borrowed from a station
somewhere else, quoted to four significant figures with the factoring error left
out.

A continuous sensor avoids the problem entirely, **but only by having actually run
for a year**. Until then nothing here produces an AADT, because no arithmetic
creates one:

- Factoring a short count needs factors from a continuous station in the same
  factor group — and group membership is itself a year-long finding. It cannot be
  asserted from road class or a map.
- A borrowed factor set imports its own geography: that place's tourism, harvest,
  school terms and weather. It moves the error out of sight, not down.
- Extrapolating six weeks assumes the missing forty-six resemble the six, which is
  the assumption AADT exists to avoid.

So `/aadt` publishes the figure where a year of valid months exists, and otherwise
reports what is there, what is missing, and the date the answer arrives. The
interim mean is shown, labelled: *"that is not an AADT and must not be submitted
as one."*

### Eligibility comes from the rows, never the install date

Three seeded sites have been commissioned for twelve months and hold six weeks of
data. A naive version reads `CommissionedOn`, sees a year, and publishes a
six-week average wearing an annual label — a difference that is invisible once the
number reaches a report. The page shows both figures side by side and says which
one decides.

### Two corrections found by running it

- **Boundary months.** The first version failed a 401-day record for "Nov 2025
  (17 days)" and "Dec 2026 (19)" — the partial months at the ends of the record,
  which the site was never asked to cover. The validity rule now applies only to
  months the record wholly contains; their days still feed the mean.
- **The 36 extra days.** Averaging a 401-day record gives November and December
  two votes each. The figure is taken over the most recent 365 days, and the page
  names them.

### No sampling error

A full year of daily totals is a **census of the year, not a sample of it**. There
is nothing to infer, so no sampling error is quoted. What remains is measurement
error — the detector's validated band, volume-weighted across classes. (Using the
car band alone understated an all-class total by nearly half: ±2.9% against
±4.9%.) A factored short count carries both kinds of error and usually reports
neither.

`GET /v1/sites/{id}/aadt` returns `aadt: null` with a `standing` an integration can
branch on, so a pipeline cannot mistake an interim mean for an annual figure.

## Coverage: the days that are actually there

A daily total is `SUM(Count) GROUP BY day`. That gives a day with 40 buckets and a
day with 96 the same standing and the same vote in a t-test. A site that lost an
afternoon reports a real-looking daily total that is simply too small — and the
shortfall is indistinguishable from traffic going away.

**That is worse than an uncertain number: it is a number wrong in a known
direction**, and the statistics do not protect against it. They amplify it. A
confident method on a biased input returns a confident wrong answer — a study
whose after-window lost three days reads as a fall in traffic, and the change
watch would then raise that fall, with a p-value, as a real change.

### The device reports its own gaps

Absence of rows is ambiguous. A quiet trail writes no buckets at 4 a.m. because
nobody walked past; a dead camera writes no buckets because it is dead. Inferring
outages from missing rows would confuse the two, and would do it worst at exactly
the low-volume sites where a count matters most.

So `DataOutage` is a record the edge device writes, with a cause — power, network,
camera fault, obstruction, maintenance. Coverage is then computed, never guessed.

### Partial days are dropped, not scaled

Scaling a partial day up assumes the missing hours resemble the hours that are
present. They do not: outages cluster at night and in bad weather, the hours least
like the rest. Dropping costs sample size, which the intervals already report
honestly. A day must be **≥ 95%** measured to be used — stated as a convention,
because even a 95% day understates if the gap lands on a peak.

The filter lives inside `DatedSeriesAsync`, so studies, the change watch and the
evidence pack all inherit it from one place. It matters most for the zero-fill
there: a day with no counts because nobody drove past is a real zero, and letting
a dead camera in as a hard zero would read a broken sensor as a perfectly safe
junction.

### What it changed on screen

- A study reports **measured** days, not planned: "14 / 10 days", with the causes
  named per site — the measured site's camera fault and the control's power cut
  are not pooled into one sentence.
- A control that lost days is called out separately. A difference-in-differences
  is only as sound as the weaker of its two series.
- Unequal windows get their own caveat: means stay comparable, but the shorter
  side carries more day-of-week imbalance, and if the lost days were weekdays the
  comparison is tilted, not merely noisier.
- `/watch` skips a site that is **down right now** — its recent figure is still
  falling, so any fall measured there is the outage, not the street.
- The dashboard counts sensors as online when data arrived, not when the device
  last claimed to be fine, and reports measured uptime derived from the outage
  record. It previously read "99.5% uptime" beside a site that had been dark for
  three days.
- The API carries `coverage` plus two codes: `incomplete_coverage` and
  `site_currently_down`. The second exists because a scheduled pull against an
  open outage shows a decline that is not a trend.

## Provenance on every API response

Every page in this application states what its numbers are worth. None of that
reached an API customer. An accuracy endpoint existed, but as a *separate call
nobody joins* — so in practice the figures and their uncertainty travelled apart,
which means they travelled alone.

That is worse than having neither. A city pulls counts into its own reporting
tool and republishes them as settled fact, under its own name, with the caveats
stripped off somewhere this product cannot see. **The honesty has to ride on the
same response as the number, or it does not exist.**

So `/v1/sites/{id}/counts`, `/classes` and `/safety` all carry a `provenance`
block: the model version and its licence standing, the per-class error bands, and
a list of machine-readable caveats.

| Code | Means |
|---|---|
| `model_changed_in_window` | The detector was replaced inside the range requested. Any comparison across that date mixes two instruments. |
| `accuracy_not_measured_on_running_model` | Validated, but against an earlier version. **No band is published** — carrying the old one across a retrain would make it a claim. |
| `never_validated` | No hand count has ever been done here. |
| `too_few_runs_for_band` | Fewer runs than the minimum a band needs. |

The code matters more than the prose beside it. Documentation is read once by a
developer and never again by the pipeline; a code can be branched on, so a
publishing job can refuse to put a confounded figure on a council's open data
portal without anyone having to remember.

Where accuracy is stale it is **withheld rather than attached with a note**. A
band in the payload gets used; a note beside it does not.

`/safety` also carries the conflict definition itself — the 5.0 s PET threshold,
the severity bands, the minimum count to rank, and the statement that a conflict
is not a crash. A rate published without its threshold is comparable to nothing.

## What changed

A before/after study asks whether the thing you built worked. `/watch` asks the
question that pays for measuring continuously in the first place: a city has
dozens of locations and looks at three, and the product earns its renewal by
saying which of the others is worth a look this week.

The trap is obvious once stated and almost universally fallen into. Eleven sites
by six metrics is sixty-six tests; at the usual 5% each, **three come back
positive every run from noise alone**. A tool that cries wolf three times a week
is one the customer stops opening, which costs more than missing a real change
would have.

So the whole fleet is corrected as one family with Benjamini–Hochberg at
q = 0.10, and the page prints both numbers — what a plain 95% test flagged and
what survived — because the gap between them is the argument for correcting at
all and is invisible otherwise. FDR rather than Bonferroni is a deliberate
choice: Bonferroni is right for a confirmatory test and wrong for a screen, where
it would miss nearly everything real. About one in ten raised sites will be
noise, and the page says so, because the engineer who drives out to look is
entitled to know the rate before they go. Metrics at one site move together, and
the procedure holds under exactly that positive dependence.

Two kinds of site are excluded rather than tested, and both are named on the page
— a site left out silently is a site presumed quiet:

- **A recorded intervention covers the window.** That change is explained, not
  news; it belongs in the before/after study.
- **The detector changed inside the window.** Any shift is partly the new model,
  so raising it would send somebody out to look at a junction that never moved.
  This reuses the model register directly.

`Stats.PValue` needed a real t-distribution, so `Stats` grew a regularised
incomplete beta by continued fraction and a Lanczos log-gamma. Both are written
out rather than pulled in: a page that lectures about method should be able to
say where its own numbers come from. They are exact to twelve decimal places
against the closed forms at df = 1 and df = 2, and converge on the normal at
large df.

## Data protection

An EU authority putting cameras into public space cannot buy anything until it
has written a data protection impact assessment — large-scale monitoring of a
publicly accessible area is one of the cases the GDPR names outright. That
assessment, not the demo, is the real gate on this market, and what it asks for
is an inventory rather than a slogan.

`/data-protection` reads the inventory out of the live database on every load:
what each store holds, its classification, the legal basis, the retention and the
measured age of the oldest row. A retention policy nobody measures is a sentence
in a document, not a control.

**Pseudonymous is not anonymous, and the page says so.** Anonymous data falls
outside the GDPR entirely; pseudonymous data has had the identifiers replaced but
could still single someone out, and is personal data in full. The parking token
is a salted rotating hash that cannot be reversed to a plate — but within its
rotation window it could pick out one vehicle's stays, so it is pseudonymous.
Calling it anonymous is the easier sentence and the wrong one: a competent DPO
tests exactly that claim, and a vendor caught making it has lost more than the
point they were trying to win. Everything else here is a count, which is
genuinely anonymous, which is why counts carry no retention limit — there is no
person in them to protect and an authority buying a trend needs years of them.

**Building the page found a real defect in the product.** `VehicleToken` was
written on every parking row and read by nothing — not the parking page, not the
analytics, not the API. It exists so the edge unit can match a departure to an
arrival; once both times are recorded that job is done. Pseudonymous personal
data kept for no purpose cannot be defended as adequate and relevant to one,
because there is no longer one. Closed stays are now written without a token, and
the page offers an operator a purge for the rows that predate the fix. The purge
is a button rather than a silent job: deletion is irreversible, and the counts it
reports are what a DPO will be shown.

Customers see their own figures, not the fleet's — they are the ones writing the
assessment.

## Model register

Two pages in this product make a claim that fails without this one. The accuracy
page publishes an error band; the safety page says a rate published with its
threshold can be compared with its own a year later. Neither holds if the
detector was quietly replaced in between — **a measurement is only as stable as
the instrument that took it, and a vision model is an instrument that gets
replaced every few months.**

So `/models` keeps every version, retired ones included, with where its weights
came from and what they may be used for. Three things follow from it:

- **An accuracy figure belongs to one model version.** A site running a version
  that has never been validated there has *no* accuracy figure, however many runs
  were done on the version before. `/accuracy` withholds the old number rather
  than carrying it across — carried across a retrain it stops being evidence and
  becomes a claim.
- **A before/after study that spans a model change is measuring the model.** If
  the detector changed between the two windows, part of the difference is the new
  detector, and nothing downstream separates the two. A change *inside* a window
  is worse: that window's mean is a blend of two instruments. The study page and
  the evidence pack both say so, and in the pack it is printed first — it is the
  only warning there that can make the headline figure wrong rather than merely
  uncertain.
- **Licence standing is a procurement fact, not a footnote.** The common
  off-the-shelf detectors ship under AGPL-3.0, whose network-use clause reaches a
  hosted service: serving results from those weights obliges us to offer the whole
  service's source to whoever receives them. Each version records what it
  descends from and whether it can be sold, and "we'll check" does not survive a
  tender.

A customer sees their own sites but every model version, retired ones included.
The lineage of the weights is an answer they are entitled to, and a version
withdrawn for a licence problem is exactly the kind of thing a vendor is tempted
to drop quietly.

## Pilots

This market buys through a short paid evaluation: a few thousand euros and six to
ten weeks on CCTV the authority already owns. It takes the hardware out of the
first conversation and ends in the reference the next sale needs. The trap is
that most municipal cameras were bought so a person could watch a junction, not
so a machine could count one — and a fee taken for measurement the estate cannot
produce buys a *failed* reference, which is worth less than no reference at all.

So `/pilots` decides feasibility mechanically, before an invoice exists. A pilot
goal is stated in the same vocabulary the camera assessment uses (`CameraOutput`),
which is the whole reason it can be decided from thresholds rather than promised
in a meeting. Each goal is matched to the narrowest source it names:

| Goal names | Judged against |
|---|---|
| A camera | that camera alone |
| A site | the cameras at that site |
| Neither | anything in the estate |

Most pilot locations are not sites yet — that is what a pilot is for — so without
the camera binding a goal pinned to a weak feed would be assessed against the
customer's best camera somewhere else and come back deliverable. That is exactly
the promise a pilot exists to avoid making.

Where a goal fails, the page gives the reason per camera with the number in it
("7.4 px per metre of scene; 8 needed to track a vehicle"), not "not possible".
The customer may own a better camera they did not think to offer, and the reason
is what tells them which one to look for.

The page also checks the recorded outcome against the cameras and says so when
they disagree. A pilot refused as undeliverable whose goals now assess as
deliverable is revenue left on the table. A pilot *sold* with goals the estate
cannot carry is a commitment that will be broken on the first delivery date —
stated first and in stronger words, because it is the failure this whole feature
exists to prevent.

## Surrogate safety

The reporting a European city owes under Implementing Regulation (EU) 2026/1554
is drawn from the CARE database, police records and hospital records — from
collisions that have already happened. A city trying to halve road deaths by 2030
therefore cannot use its own mandated indicators to find out whether a measure
worked: it has to wait for the harm to accumulate first. Surrogate measurement
answers the question the mandated indicators structurally cannot, which is why it
is the one genuine demand driver this market still has.

That only holds if the figures are defensible, so `/safety` publishes its method:

- **A conflict is a post-encroachment time of 5.0 s or less.** Severity is a band
  of PET and nothing else (critical < 0.8 s, serious < 1.3 s, moderate < 1.9 s,
  slight < 2.6 s). PET shifts by more than half a second on the choice of
  reference point alone, so a rate published without its threshold cannot be
  compared with anyone else's — or with its own a year later after a retrain.
- **Every count carries a 95% Poisson interval** (Byar's approximation: the
  standard method for rare-event rates normalised to a population, within ~1% of
  the exact chi-square interval and checkable by hand).
- **Sites are compared against the network's own rate**, not ordered by their
  own. The question an authority asks is "is this worse than our roads generally,
  by more than the counting noise", which is observed against expected with an
  interval. A site is called out only when the whole interval sits one side of
  parity.
- **Fewer than 5 observed conflicts and a site is not ranked at all.** At three
  events the interval spans roughly a factor of five; an ordered position implies
  precision that is not there, and a city that resurfaces the wrong junction
  because of it has been harmed by the product.
- **"Not distinguishable" comes with what would settle it** — how many conflicts
  at the rate seen so far, and therefore how much longer to watch. Where no such
  figure is shown, the site sits too close to the network rate for waiting to
  separate it, and should be judged on something else.

Severity is reported beside the rate and kept out of the ranking arithmetic: the
previous severity-weighted score was invented rather than derived, never stated
on the page, and weighting a Poisson count destroys the assumption that lets an
interval be put on it.

A conflict is not a crash, and the product does not claim to have calibrated the
relationship for any particular road.

## Evidence packs

The first output of the product that survives without the product. A city does
not buy a dashboard; it buys the ability to defend a decision in a council
chamber, a funding application or a plan annex, months later, to people who were
not in the room. `/download/studies/{id}/evidence.html` produces a single
self-contained HTML file — no stylesheet, script or font to fetch — that opens
anywhere and prints to PDF, alongside `series.csv`, the daily series every figure
was computed from.

The pack is built to argue against itself. Grounds on which the result could be
challenged are printed **before** the findings, not after:

- the site has never been validated against a hand count, or has too few runs to
  state an error band;
- the study has no control site;
- a metric is reported from a site whose cameras are not rated for it — the
  cross-check that exists only because the camera assessment does.

It carries the measurement error band per road-user class, the validation runs
themselves with method and observer, the cameras that produced the counts with
what each is rated for, and the counting conventions that change the answer
(local-midnight windows, zero-filled count days, Welch intervals).

Volume is reported as an increase or a decrease, never as an improvement or a
worsening. Whether fewer motor vehicles is success depends on what the scheme set
out to do, and nothing in the data says which. Speed, conflicts and active-mode
use are reported directionally because their intended direction is not in
dispute.

Each pack generated is recorded against the customer, so there is a record of
which version of a figure was handed out and how many caveats it carried at the
time.

## Camera sources

The software-first model: process cameras the customer already owns, so there is
no unit to manufacture, certify, ship or stock. What that removes in capital it
gives back in uncertainty about the input — a camera chosen years ago so a person
could watch a junction is frequently a poor instrument for counting one.

`/cameras` assesses each registered camera against published thresholds and says
which of six outputs it can carry: volume counts, vehicle classification, walking
and cycling, speed profile, turning movements, conflict analysis.

The thresholds are stated rather than tuned, so a customer's engineer can dispute
a number instead of a verdict:

| Factor | Threshold | Why |
|---|---|---|
| Pixels per metre | 8 / 16 / 25 | Track a vehicle / separate vehicle types / separate walking from cycling. A person is about half a metre across, which is why the last is hardest. |
| Frame rate | 8 / 12 / 20 fps | Follow a road user between frames / produce a speed / resolve post-encroachment time, which is measured in tenths of a second. |
| Geometry | — | A street-level view loses road users behind each other, worst when the street is busiest. A PTZ camera cannot hold a counting line at all. |

Pixels per metre is frame width divided by scene width, so a 1080p camera asked
to cover 110 m of corridor fails the active-modes threshold that the same camera
would pass over 28 m. Qualifiers (no night image, uneven coverage across an
oblique view) narrow a supported output rather than removing it, and are reported
separately from blockers.

## Before/after studies

The usual before/after in this market is two totals and a percentage. That number
credits the intervention with the season, the weather and everything else that
moved in the same weeks, and it never says whether the change is bigger than the
week-to-week noise it was measured against.

A `Study` here is a first-class record because a credible evaluation is defined
by what it throws away and what it compares against, not only by the date of the
works:

- **Washout.** Days either side of the intervention are excluded — construction,
  and the weeks before people change their habits.
- **Equal windows**, aligned to local midnight at the site. A window that starts
  mid-afternoon makes its first and last days partial, and a partial day in a
  daily series is an outlier that inflates the variance and buries the effect.
- **A control site**: comparable, untreated, and belonging to the same customer.
  Where one exists the headline figure is a difference-in-differences — what
  happened here over and above what happened there. Where one does not, the study
  says so prominently and reports the raw change instead.
- **Intervals, not percentages.** Each metric carries a Welch 95% interval over
  daily values. An interval crossing zero is reported as "no detectable change".
- **Stated limits.** Every study lists what it cannot account for, on the page
  rather than in a footnote.

Counting days matters: a day with no conflicts is a real zero and enters the
series as one, otherwise a rare event's mean is computed only over the days it
happened on. A missing speed, by contrast, is not a speed of zero, so that metric
skips the day.

## Repository layout

```
index.html, assets/      Public site (GitHub Pages → gatevio.com)
src/Gatevio.Web/         The application
  Data/                  Domain model, traffic behaviour model, seeder
  Services/              Analytics (read side) and the live feed
  Api/                   REST API under /v1, key-scoped per customer
  Components/            Blazor pages and the chart primitives
```

## Running it

Requires the .NET 10 SDK.

```bash
dotnet run --project src/Gatevio.Web/Gatevio.Web.csproj --urls http://localhost:5280
```

On first run the seeder generates 42 days of measurements across 10 sites and 13 sensors.
No physical hardware is required: a background service keeps the feed advancing, including
one deliberately offline unit that drains its buffer and comes back — the demonstration of
why an edge device that counts locally matters.

## Sign-in

Two roles: **Operator** (Gatevio staff, sees every customer) and **CustomerUser** (confined
to one customer). A customer's id is read from the signed-in principal only — never from a
route, query string or form field — so another customer's data is not reachable by editing
a URL.

Demo accounts are created from a configured password and nothing else:

```bash
# anywhere other than local development
export Gatevio__DemoPassword='choose-something'
```

**With no password configured, no accounts are created at all.** That is deliberate: it
means an environment nobody has configured cannot be entered with a default password. Local
development reads the value from `appsettings.Development.json`.

Accounts: `operator@gatevio.com`, plus the contact email already on each customer record.

## Database

SQLite, schema managed by EF Core migrations. The app applies pending migrations on start,
so a fresh deployment needs no manual step.

```bash
# after changing an entity
dotnet ef migrations add <Name> --project src/Gatevio.Web/Gatevio.Web.csproj \
  --output-dir Data/Migrations
```

A database created before migrations existed has the tables but no `__EFMigrationsHistory`;
the app refuses to start and says so. Delete `src/Gatevio.Web/gatevio.db` and its `-wal`/
`-shm` files — it holds generated demo data only and reseeds in about ten seconds.

## API

Key-scoped per customer via an `X-Api-Key` header. A request for a site the key does not own
returns `404`, not `403` — the existence of another customer's site is not disclosed.

```bash
curl -H "X-Api-Key: gv_live_..." \
  "http://localhost:5280/v1/sites/1/counts?from=2026-12-09&to=2026-12-12"
```

Dates are local calendar days at the site, so a window never returns a partial day at
either end. Endpoints: `/v1/sites`, `/counts`, `/classes`, `/accuracy`,
`/turning-movements`, `/safety`, `/occupancy`, `/audience`, `/health`.

## Status

The public site is live. The hosted application is not deployed yet — sign-in on the site
explains this rather than failing silently. Production hosting is next.
