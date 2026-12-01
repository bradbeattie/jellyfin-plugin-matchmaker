# Matchmaker for Jellyfin 12

> [!WARNING]
> This repository is entirely vibecoded: an AI wrote the code, tests and documentation, and a person directed it. No one has reviewed the code line by line. Use it at your own risk.

A **More Like This** provider for movies and series. Titles you've grouped into **sets** by hand get a large bonus, so they normally lead. Titles are scored on what they actually share: the people who made them, the characters in them, plot and tags by meaning (via Meilisearch), genres, studios, TMDb and personal collections, release year and parental rating. Values that many titles share count for less, and titles you've already watched lose 20% of their score instead of disappearing.
## Why

Jellyfin 12's built-in "Local Genre/Tag" provider scores movies on genres, tags, studios, directors and actors. It leaves out:

- **Other crew.** Writers, producers, composers and series creators score nothing.
- **Year and parental rating.** Neither is used. Jellyfin 10.10 used both, and 10.11 dropped them.
- **Billing order.** Every credited actor counts the same, so a 40th-billed extra counts as much as the lead.
- **Rarity.** Sharing "Drama" counts as much as sharing a rare tag.
- **Collections.** Films in the same TMDb collection get no bonus.

It also hides watched films completely. For series, it does no scoring at all: it returns random shows that share a genre or tag.

## Sets

Sets are hand-made "these belong together" relations, entered on the settings page's **Sets** tab:

```yaml
Same story, told twice: [tt1111111, tt2222222]

Lead actor's later role:
  - [tt3333333, tt4444444]   # Film A, Film B
  - tt5555555                # Film C
```

Each set is a name and a list of titles. Everything in the list relates to everything else in it. A nested list is a sub-group: its titles relate to the rest of the set but not to each other. Above, Film C shows Films A and B, and each of them shows Film C, but A and B don't show each other.

Titles related by a set earn a **set member bonus**, +100 points by default, on top of what they score. That's far more than titles usually score from what they share, so set members normally lead, with the ones that also share the most first. The bonus is counted once, however many sets relate a title. It's added before the watched penalty, so a watched set member loses its share of the bonus too: at the default 20% it keeps 80 of the 100 points and still leads, while at 95% it keeps 5 and falls back among the rest. Set members show even below the minimum score, and the preview lists the bonus next to the set's name. They still respect each user's library access and parental limits, and titles not in your library are skipped. A title in several sets shows everything they relate it to, once.

| Syntax | Meaning |
|---|---|
| `Name: [A, B, C]` | A, B and C all relate to each other |
| `Name: [A, [B, C]]` | A relates to B and to C; B and C don't relate to each other |
| `Name: [A, [B, C], D]` | B and C each relate to A and D, but not to each other |
| One `- id` per line under `Name:` | Same as `[ … ]`, with room for a `# title` comment on each line |
| `tt1234567` or `imdb:tt1234567` | IMDb id (movies and series) |
| `"tmdb:12345"` | TMDb **movie** id (quoting it inside `[ ]` is the safe habit) |
| `"tvdb:123456"` | TVDb series id |
| `# …` | Comment |

Rules:

- Set names must be unique, and are used in warnings and in the preview.
- Quote a name that contains `: ` or starts with `[`, `{`, `-`, `*`, `&`, `!`, `%`, `@` or a quote character.
- Indent with spaces. In the settings box, the Tab key inserts two spaces.
- TMDb numbers movies and shows separately, so `tmdb:` ids only ever match movies. Relate series by IMDb or TVDb id.
- The older one-line format (`tt1, tt2/tt3  # name`) is still accepted and detected automatically. Inside YAML, `tt1/tt2` also works as a shorthand for `[tt1, tt2]`.

As you type, the settings page checks the text with the plugin's own parser and lists any problems with line numbers. It won't save text it can't read at all. If unreadable sets reach the server some other way, the plugin keeps the last good sets and logs the error. Untick **Set member bonus** to switch sets off without losing them.

## How a score is built

For each title of the same type (movie or series), the provider adds:

| What both titles share | Default points | Notes |
|---|---|---|
| Director | 1 | per shared person |
| Series creator | 1 | per shared person |
| Writer | 1 | |
| Actor | 1 | Full points when both are top-billed. Each later billing counts less, without ever reaching zero: the 2nd-billed counts 80%, the 5th half, the 15th about a fifth, the 30th about an eighth. This applies in both titles, so two leads score 1, while a lead with a 15th-billed cameo scores about 0.2. Guest stars count as actors. |
| Composer | 1 | TMDb doesn't supply composers; they come from NFO files. |
| Producer | 1 | TMDb lists several per film. |
| Other crew | 1 | Any other credited role, such as editor or narrator. TMDb doesn't supply these; they come from NFO files. |
| Genre | 2 | per shared genre |
| Tag | 4 | per shared tag (TMDb keywords and your own), except tags on the "Tags to ignore" list. That list starts with TMDb keywords about how a film was made or released rather than what it's about (such as "duringcreditsstinger", "based on novel or book" and "sequel"), which would otherwise link unrelated films. Edit it on the settings page; it applies to Meilisearch tag similarity too. |
| Studio or network | 1 | per shared studio |
| TMDb collection | 2 | The franchise TMDb assigns. |
| Your collections | 2 | Per shared collection you made in Jellyfin ("Christmas", "Heist films"). Collections Jellyfin created from TMDb are skipped here, so franchises don't count twice. All collections are read with the index in a single query, and editing one triggers the usual background rebuild. |
| Original language | 2 | Only added to titles that already share something above, so two films never match on language alone. TMDb supplies a language code ("ko") and OMDb a name ("Korean"); both count as the same language. |
| Production country | 1 | Per shared country, and only added to titles that already share something above. TMDb supplies countries for movies but not for series. |

Genres, tags, studios, collections, languages and countries are then multiplied by a **rarity factor** (shared people always earn their full weight, and the preview shows every discount, such as "Genre: Drama (in 1,171 of your titles, score dropped by 37% from 2.0 to 1.3)"). A value only two titles share keeps full points. A value every title has drops to 60% at the default 40% strength. The factor follows the log of how many titles have the value, so a genre that half a 2,000-film library has keeps about 64% of its points.

On top of that, titles that share at least 3 people get a **people carried over** bonus of up to 10 points. It looks at the whole team behind each title, cast and crew together, and asks how much of the smaller team also worked on the other. Each person is weighted by how much they matter to the title, using the role weights and the billing curve above: at the default weights a director, a writer and a lead actor each count 1, and a 20th-billed actor under 0.2. Someone with two roles counts for both, and someone with a smaller role in the other title (a director who only cameos there) carries over at the smaller weight. The share is squared, so a largely intact team stands out: everyone carried over earns 10, three-quarters about 5.6, half 2.5, and a quarter about 0.6. This is what lifts a sequel or an ensemble reunion with the same director, writers and leads well above two films that merely share one actor.

Titles that share **characters** get up to 10 more points, even with entirely different casts, so two films about the same detective find each other. Character names are compared with BM25, the ranking formula search engines use. Each title's characters form a small document of words, plus each full name as a phrase, and the viewed title's characters are the search. In practice:

- **Rare names dominate.** A detective's surname, their rival's or their sidekick's appears in few titles, so it counts heavily. Generic roles like "Bartender", "Nurse" or "Police Officer #2" appear everywhere and count for almost nothing.
- **Lead characters count more.** Each word is weighted by the billing of the actor playing the character, using the same curve as actors.
- **Spellings are reconciled.** Notes in brackets ("(voice)", "(uncredited)"), abbreviated titles (Dr., Mrs.), initials and numbers are dropped. "Name / Alias" counts as two characters. Credits that aren't characters ("Himself", "Narrator", "Additional Voices") are skipped. "Dr. Ann Example" and "Ann Example" match fully. "Example" alone matches partly, through the shared rare word.
- **The score is a share.** It's the viewed title's BM25 score against the other title, divided by its score against itself. On a test library, a second film about the same detective, with a different cast but the same detective, sidekick and landlady, scored 47% (about 5 points). A reboot with the same characters and reshuffled billing scored 80%, and a film sharing only "Bartender" scored 0.5%.

**Plot similarity (needs Meilisearch).** "Similar plot" is ticked by default, but without a Meilisearch connection it simply does nothing. With one, descriptions are compared by meaning rather than by words, so a heist film matches a robbery film. The plugin hands this to a Meilisearch server you already run:

- **Connection.** By default it reuses the address and API key from the Meilisearch plugin's settings, so there's nothing to enter twice. You can enter your own instead.
- **Its own index.** It keeps a small index, `jellyfin-similarity-plot` by default (the "Plot index" setting), holding each title's id, type and description (taglines are left out: they're marketing lines that say more about tone than story), with a Hugging Face embedder (`Alibaba-NLP/gte-modernbert-base` by default, which needs Meilisearch v1.26 or later) that runs inside Meilisearch. It deliberately doesn't reuse the Meilisearch plugin's index: that plugin rebuilds its index from scratch after every library scan, which would throw the embeddings away and force a full re-embed each time.
- **Only changes are sent.** Whenever the plugin rebuilds its own index, it compares each title's text with what it last sent (recorded in `plot-sync.json` in its data folder) and sends only new, changed and removed titles, so Meilisearch re-embeds only those. "Sync now" on the settings page does the same on demand, using the saved settings (it refuses to run while the Meilisearch settings on the page differ from the saved ones). "Check connection" shows how far Meilisearch has got, including tasks still queued and a live percentage for the job it's working on, and refreshes itself every 5 seconds until Meilisearch is idle. Meilisearch works through one queue for all indexes, so a long first embedding delays anything queued after it, even creating the tags index.
- **Scoring.** For each More Like This request it asks Meilisearch for the 100 nearest descriptions, with a 2-second timeout. Similarity scores between descriptions bunch together, so they're rescaled: the median of those 100 scores nothing, and a near-identical description earns the full 40 points.
- **Failing safely.** If Meilisearch is unreachable, scoring carries on without plot and retries after a minute. A title that isn't embedded yet simply gets no plot points.
- **First run.** Meilisearch downloads the model (a few minutes), then embeds the whole library once. On modest hardware a large library can take a while; after that, only new or edited titles are embedded.
- **Similar tags.** "Similar tags" does the same for tags, so "bank robbery" matches "heist" even though the exact-match tag signal treats them as unrelated. Tags get their own index, `jellyfin-similarity-tags` by default (the "Tags index" setting), with their own embedder. The plot index never sees tags, and a title with no tags isn't embedded at all, rather than as blank text (blank entries would all look alike). Tags on the "Tags to ignore" list are left out, as they are from exact tag matching. It's ticked by default too, and worth up to 40 points, the same as plot.
- **API key.** The key needs permission to create the index, change its settings, add and delete documents, and search. The Meilisearch plugin's own key normally can. A key restricted to the index pattern `jellyfin*` also covers `jellyfin-similarity-plot` and `jellyfin-similarity-tags`.

Titles that share at least one of the above then get:

- **Year released:** up to 1 point for the same year, shrinking evenly to 0 at 30 years apart.
- **Parental rating:** up to 2 points for the same rating, shrinking evenly to 0 at 3 rating years apart. Ratings use Jellyfin's age scores (G = 0, PG-13 = 13, R = 17, Canada's 18A = 18), so this works across countries: a 7+ film keeps two-thirds of the points against an 8+ one, while PG-13 vs R (4 years apart) and 7+ vs 18+ get nothing. It's skipped when either title is unrated.

Then **different genres** scale the score down. The plugin works out what share of the two titles' combined genres only one of them has, with each genre weighted by rarity, and the score loses up to 40% in proportion. Completely different genres cut it by 40%, and identical genres leave it alone. Because of the rarity weighting, an animated family comedy (Animation, Family, Comedy) against a horror comedy loses most of the 40%, while a film that only lacks "Drama" loses almost nothing. There's no penalty when either title has no genres, since that's missing metadata rather than a difference. Tags aren't penalised: TMDb keywords are too numerous and inconsistent.

Last, a **watched** title loses 20% of its total (95% in the Suggestions tab's rows; see below). A series counts as watched once every episode has been played.

The plugin's settings page has four tabs: **Sets**; **Scoring** for people, metadata, year, rating and adjustments; **Meilisearch** for plot and tag similarity, the connection, and index status; and **Preview**. Save covers every settings tab at once, while "Reset to defaults" resets only the tab you are viewing (the Sets tab has no reset, since there's no sensible default for your own sets). The page reopens on the tab you last used. Every feature has a checkbox, so you can switch off anything you don't want, such as character matching or the watched penalty, and every number is adjustable. Unticking a role also leaves it out of the people-carried-over bonus. On the **Preview** tab, type a title (or paste a details-page link) to see the top 15 (set "Show" to match your app) with a line-by-line breakdown of each score. Titles from sets are marked in blue with the set's name. The preview uses the values on the other tabs before you save them, plus your own library access and watched history. Below the list, the preview also shows what More Like This would show **without this plugin**: it asks Jellyfin's own similar-items manager, with your library's providers and order, while this plugin stands aside for that one request (other requests are unaffected). Titles both lists share are marked. Enter a second title under "Compare with" to see just that pair's score, line by line, even when it's below the minimum score. Comparisons work between two movies or two series, and the order matters slightly: character and plot scores are measured from the first title's point of view.

## Build

With Docker only (no .NET needed): `./build.sh`. It runs the tests and puts a ready-to-copy plugin folder in `dist/Matchmaker_<version>.0/`, containing `Jellyfin.Plugin.Matchmaker.dll` and `YamlDotNet.dll` (the YAML reader for sets).

With the .NET 10 SDK installed:

```sh
dotnet test  tests/Jellyfin.Plugin.Matchmaker.Tests
dotnet publish src/Jellyfin.Plugin.Matchmaker -c Release -o out   # then take both DLLs from out/
```

Pull requests are built and tested on GitHub, which uploads the `Matchmaker_<version>.0` folder as a workflow artifact.

## Versions and releases

Versions follow [semver](https://semver.org) and come from git tags (`v1.4.2`). Jellyfin compares four-part versions, so release `1.4.2` ships as assembly and folder version `1.4.2.0`. The fourth part is always `0`.

Every push to `main` runs [semantic-release](https://semantic-release.gitbook.io), which reads the [Conventional Commits](https://www.conventionalcommits.org) since the last tag:

| Commit | Release |
|---|---|
| `fix: …` | patch (1.4.2 → 1.4.3) |
| `feat: …` | minor (1.4.2 → 1.5.0) |
| `feat!: …`, or a `BREAKING CHANGE:` footer | major (1.4.2 → 2.0.0) |
| `docs:`, `chore:`, `refactor:`, `test:`, `ci:` … | none |

A release tags the commit, creates a GitHub release with notes built from the commits, and attaches the plugin zip, its MD5, and `manifest.json`. To release a specific version by hand (the first `1.0.0`, say), run the **Release** workflow from the Actions tab and enter the version.

## Install

### From the plugin repository

In Jellyfin, open **Dashboard → Plugins → Repositories**, add a repository with this URL, then install **Matchmaker** from the catalog:

```
https://github.com/bradbeattie/jellyfin-plugin-matchmaker/releases/latest/download/manifest.json
```

Jellyfin then offers each new release as an update.

### By hand

1. Stop Jellyfin.
2. Put both DLLs in a `Matchmaker_<version>.0` folder inside your server's plugins directory:
   - Docker: `/config/plugins/` inside your config volume (linuxserver images: `/config/data/plugins/`)
   - Windows: `%ProgramData%\Jellyfin\Server\plugins\`

   The release zip has the DLLs at its top level, because Jellyfin's catalog installer makes the folder itself. Unzip it into the folder:

   ```sh
   unzip matchmaker_1.2.2.0.zip -d Matchmaker_1.2.2.0
   ```

   The zip from a pull request's build already holds the `Matchmaker_<version>.0` folder, so unzip it in the plugins directory as it is.
3. Delete any older `Matchmaker_…` folder, so Jellyfin doesn't see two copies.
4. Start Jellyfin. **Matchmaker** should appear under Dashboard → Plugins.

Your settings live in the server's plugin configuration directory as `Jellyfin.Plugin.Matchmaker.xml`, not in the plugin folder, so they survive upgrades. You can back up or version that file.

## One-time library setup (required)

Providers run in the order saved for each library. Once enough results are collected, later providers don't run at all. So the order decides what you see:

1. Go to Dashboard → Libraries and open a movie library's **⋯ → Manage library**.
2. Under the similar item providers for Movies, move **Matchmaker** to the top, above **Local Genre/Tag** and **TheMovieDb**. Anything above it would fill slots before your sets.
3. Save, then do the same for each movie library, and for the Series section of each TV library.

The tick box beside Matchmaker has no effect. Jellyfin always runs local providers, whether ticked or not. To turn this plugin off for movies or series, untick that type on the plugin's settings page. Its slots, sets included, then go to the next provider.

When Matchmaker finds fewer matches than the page asks for (12 on the web details page), Local Genre/Tag fills the remaining slots. The **minimum score** setting controls how readily that happens.

## How it works

- Two local providers (`ILocalSimilarItemsProvider<Movie>` and `<Series>`), both named **Matchmaker**. A local provider returns library items itself, so it can score on people and metadata rather than only on external ids.
- Sets are parsed once when saved and resolved against the same in-memory index, through each title's IMDb, TMDb and TVDb ids. That's why one provider can rank set members and scored titles together, instead of needing a separate provider ranked above it.
- On first use after a restart, the plugin reads every movie (or series) and its credits, including character names, into an in-memory index. Credits come from one bulk query per 500 titles. That takes a few seconds on large libraries, and the server log reports the count and time. After library changes, the index is rebuilt in the background, at most once a minute. A newly added title still gets its own More Like This right away, because the viewed title is always read live.
- Each request scores the index in memory. It then makes two quick database queries: one for which titles the user may see (allowed libraries, parental limit, blocked tags), and one for which they have watched.
- Items with the same IMDb, TMDb or TVDb id count as one title: a copy of the film you're viewing never shows, duplicates in the results show once (the copy you can access), and watching any copy counts as watching the title. Chains of copies are linked too: if A and B share an IMDb id and B and C a TMDb id, all three are one title. You can switch this off.
- Settings take effect on the next page load. Results aren't cached.

## Suggestions tab

A movie library's **Suggestions** tab has "Because you watched…" and "Because you like…" rows. Jellyfin fills them through a separate batch request, which goes to one provider only: the first one it finds that supports batches. Plugins are found before the server's own providers, so Matchmaker gets these requests. Library provider order doesn't apply here.

- The rows use the same scoring and sets as More Like This, but with their own **watched penalty**, 95% by default rather than 20%. Watched titles drop to the end of a row instead of crowding out ones you haven't seen, but a row is never left empty just because you've seen everything in it. The penalty applies to the set member bonus too, so a watched set member falls back with the other watched titles, while unwatched set members still lead. Both penalties are under Adjustments on the Scoring tab, each with its own checkbox.
- Anything Matchmaker can't answer goes to Jellyfin's own provider (Local Genre/Tag), so no row goes missing. That covers trailers (shown when "Enable external content in suggestions" is on), titles with no matches, and every row when Matchmaker is off.
- Untick **Suggestions tab** (or **Movies**) under **Use for** on the Scoring tab to hand all of these rows back to Jellyfin's own provider.
- If another plugin also answers batch requests, whichever Jellyfin finds first gets them.

## Limits

- **Memory.** The index lives in RAM: roughly 120 MB per 10,000 movies and series with TMDb's default of 15 actors per title, or about 210 MB with 40. Character matching accounts for 30–45% of that; while **Characters** is unticked, character names aren't kept, and ticking it again rebuilds the index in the background. While the index rebuilds after library changes, the old one stays in use, so usage briefly doubles. These figures come from synthetic libraries built with the plugin's own index code; your library's mix of cast, crew, tags and characters will move them.
- It covers Movies and Series. Trailers, music and Live TV keep their built-in providers.
- On the Movies **Suggestions** tab, Matchmaker fills only the "Because you watched…" and "Because you like…" rows. The "Directed by…" and "Starring…" rows are plain searches for that person, which Jellyfin runs itself.
- Matching is by name, ignoring case and surrounding spaces, which is how Jellyfin itself stores people. Two different people with the same name count as one.
- Sets match the provider ids Jellyfin has for each title. If a set member doesn't show, check its IMDb, TMDb or TVDb id under **Edit metadata → External IDs**.
- The web details page shows 12 titles. If a title has more set members than that, only the 12 highest-scoring appear.

## Logging

Index builds and settings changes log at Information. Per-request messages log at Debug under `Jellyfin.Plugin.Matchmaker`.
