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

## API

Key-scoped per customer via an `X-Api-Key` header. A request for a site the key does not own
returns `404`, not `403` — the existence of another customer's site is not disclosed.

```bash
curl -H "X-Api-Key: gv_live_..." \
  "http://localhost:5280/v1/sites/1/counts?from=2026-12-09&to=2026-12-12"
```

Dates are local calendar days at the site, so a window never returns a partial day at
either end. Endpoints: `/v1/sites`, `/counts`, `/classes`, `/turning-movements`, `/safety`,
`/occupancy`, `/audience`, `/health`.

## Status

The public site is live. The hosted application is not deployed yet — sign-in on the site
explains this rather than failing silently. Production hosting is next.
