# Indexers

An indexer is a site or service Cinomni asks for releases. Cinomni ships with no indexers configured:
you choose your own sources, under **Console → Indexers**.

## Three kinds

| Kind | Use it for |
|---|---|
| **From a catalog source** | Sites a catalog source you subscribed to has a definition for. Pick one from the catalog on the Indexers page and fill in what it asks for. |
| **Torznab / Newznab** | Any service that speaks one of these APIs, including an indexer proxy you already run. |
| **Definition** | A site that speaks neither. You upload a declarative definition (JSON) describing how to search it and read its results. |

A Newznab release that is already a video file can be downloaded when a Usenet server is configured
(see [Downloads](downloads.md#usenet)). A packed release is refused. Repair and unpacking are not built.

## Adding a Torznab or Newznab indexer

**Add indexer**, then:

| Field | What to enter |
|---|---|
| Name | How it appears in results and reasons. |
| Protocol | Torznab or Newznab. |
| Base URL | The API address the service gives you. |
| API key | If the service needs one. Stored encrypted; requires `CINOMNI_SECRET_KEY`. |
| Movie categories / TV categories | The category numbers to search in. |
| Supports movie search / TV search | Whether to ask it for each kind. |
| Movie / TV search params | The parameter names it accepts (for example an IMDb or TVDB id), comma-separated. |
| Priority | The tie-break when the same release comes from several indexers: the lower number wins. Indexers can also be switched off without being removed. |

## Indexers from a catalog source

The catalog is empty until you add a catalog source (**Catalog sources → Add**): a name and an https
URL publishing a manifest of definitions ([format](../indexer-catalog-format.md)). Pick an entry from
it. Depending on the site, it asks for:

- the site address, when there are several;
- credentials (an API key, or a username and password for a site you sign in to), stored encrypted;
- **Minimum seeders**: releases reporting fewer are ignored (blank allows any);
- **Daily query limit** and **Daily detail/grab limit**, to stay within what the site allows (blank is
  unlimited);
- **Use FlareSolverr**, for a site behind a browser challenge;
- **Prefer magnet links**, when the site offers both a magnet and a `.torrent` file.

## Definitions

Under **Indexer definitions**, **Upload indexer definition** accepts a JSON document. Before saving it
you can paste a sample response the site would return and preview what the definition extracts; this
never contacts the real site. Then add an indexer with protocol **Definition** and select it.

A search request's URL template can use three placeholders, each percent-encoded where it lands:

| Placeholder | Becomes |
|---|---|
| `{{term}}` | The title. For an episode or a season, the numbering follows it (`S02E05`, `S02`). |
| `{{category}}` | The request's own `categoryMap` entry for the kind searched, or nothing. |
| `{{year}}` | The title's year (for a series, the year it first aired), or nothing when it is not known. |

The year is never added to the term on its own: put `{{year}}` where the site expects it, for example
`/search?q={{term}}%20{{year}}`, and only in a request for the kinds it helps (usually `Movie`). It may not
go anywhere it would decide the host: not in the address of an absolute template, and not where a
missing year would leave a path starting `//` (`/{{year}}/search`). A definition that does is refused
when it is uploaded or validated, rather than finding nothing on every search.

## Sites behind a browser challenge

Some sites put a browser check in front of their pages. For those, Cinomni can use **FlareSolverr**, an
isolated headless browser shipped in the compose file. It has no port on your host and can reach the
internet only through a proxy that refuses addresses on your own network. Switch it on per indexer
with **Use FlareSolverr**.

## Credentials

A stored secret is never shown again. To change it, enter a new one; saving it signs in again on the
next search. Removing an indexer also removes its stored credential and session.

## Safety

Cinomni refuses to contact an indexer whose address resolves to your own machine or local network
(loopback, private and link-local addresses). An indexer proxy running on the same host must therefore
be reached by a public name, or run where its address is not private.

Some internet providers "block" a site by answering its name with `127.0.0.1`; the indexer test then says
it resolves to a private or local network. Resolve through public resolvers instead: add
`docker-compose.dns.yml` to `COMPOSE_FILE` in `.env` (for example
`COMPOSE_FILE=docker-compose.yml:docker-compose.dns.yml`, with every other overlay you use kept in the line),
optionally set `CINOMNI_DNS_PRIMARY` and `CINOMNI_DNS_SECONDARY`, and run `docker compose up -d`. See
[SECURITY.md](../../SECURITY.md#outbound-http-indexers-subtitles-metadata-torrent-links).

## When an indexer stops answering

An indexer that fails a search is left out of the searches that follow, for five minutes, then ten, then
longer, up to six hours, so an outage costs a handful of requests and not one for every search. A search
that left one out says so, and says which ones failed, with a code such as `discovery.indexer.test_timed_out`
and never with the address, which holds your API key. **Test now** on the indexer, or an answer from it, ends the
wait at once. After three failures in a row the indexer is reported as degraded: it is on the attention list
(`GET /api/operations/attention`) and in the administrators' notifications, and the notice goes away by
itself when it answers again.

When no indexer could answer, the title is not marked as searched: the next regular search, within a quarter
of an hour, asks again, instead of leaving it for six hours as if it had been looked for and not found.

## When searches find nothing

- Check that the indexer supports the kind you are searching for (movie or TV) and has the right
  categories.
- Run **Find releases** on a title to see, per indexer, what came back and why each release was
  accepted or rejected.
- **Console → Operations** shows failed commands with their reason.
