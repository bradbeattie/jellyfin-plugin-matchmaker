# Matchmaker for Jellyfin 12

> [!WARNING]
> This repository is entirely vibecoded: an AI wrote the code, tests and documentation, and a person directed it. No one has reviewed the code line by line. Use it at your own risk.

A **More Like This** provider for movies and series. It scores titles on what they share: cast and crew, characters, plot and tags (via Meilisearch), genres, studios, collections, year and parental rating. Common values count for less. Titles you group into **sets** get a large bonus, so they normally lead. Watched titles rank lower instead of disappearing.

## Why

Jellyfin 12's built-in "Local Genre/Tag" provider:

- ignores writers, producers, composers and series creators;
- ignores year and parental rating;
- counts every actor the same, lead or extra;
- counts "Drama" as much as a rare tag;
- ignores TMDb collections;
- hides watched films entirely;
- for series, returns random shows that share a genre or tag.

## Sets

Sets are hand-made groups of related titles, entered on the settings page's **Sets** tab:

```yaml
Same story, told twice: [tt1111111, tt2222222]

Lead actor's later role:
  - [tt3333333, tt4444444]   # Film A, Film B
  - tt5555555                # Film C
```

Everything in a set relates to everything else. A nested list isn't related within itself: above, Film C relates to A and B, but A and B don't relate to each other.

Set members get a **+100 bonus** by default, counted once however many sets they share. The watched penalty applies to the bonus too. Set members show even below the minimum score, but only to users who can see them.

| Syntax | Meaning |
|---|---|
| `Name: [A, B, C]` | A, B and C all relate to each other |
| `Name: [A, [B, C]]` | A relates to B and C; B and C don't relate |
| One `- id` per line under `Name:` | Same as `[ … ]`, with room for a `# comment` |
| `tt1234567` or `imdb:tt1234567` | IMDb id (movies and series) |
| `"tmdb:12345"` | TMDb **movie** id (quote it inside `[ ]`) |
| `"tvdb:123456"` | TVDb series id |

- Set names must be unique. Quote names containing `: ` or starting with a YAML special character.
- Indent with spaces. The Tab key in the settings box inserts two spaces.
- `tmdb:` ids only match movies. Use IMDb or TVDb ids for series.
- The older one-line format (`tt1, tt2/tt3  # name`) still works.

The settings page checks sets as you type and won't save text it can't read.

## Scoring

For each title of the same type, the provider adds:

| Shared | Default points | Notes |
|---|---|---|
| Director, writer, series creator, producer | 1 each | per shared person |
| Composer, other crew | 1 each | from NFO files only |
| Actor | 1 | scaled by billing in both titles: 2nd-billed 80%, 5th half, 15th about a fifth |
| Genre | 2 | |
| Tag | 4 | except tags on the "Tags to ignore" list |
| Studio or network | 1 | |
| TMDb collection | 2 | |
| Your collections | 2 | collections you made, not ones from TMDb |
| Original language | 2 | only if the titles already share something |
| Production country | 1 | only if the titles already share something; movies only |

Genres, tags, studios, collections, languages and countries that many titles share are discounted (to 60% for a value every title has, at the default strength). People are never discounted.

Bonuses:

- **People carried over** (up to 10): how much of one title's team also made the other, weighted by role. Needs 3 shared people. A sequel with the same director, writers and leads scores high.
- **Characters** (up to 10): shared character names, compared with BM25. Rare and lead names count most; "Bartender" hardly counts. Two films about the same detective match even with different casts.
- **Similar plot** (up to 40) and **similar tags** (up to 40): compared by meaning through Meilisearch. See below.
- **Year** (up to 1) and **parental rating** (up to 2): only for titles that already share something. Points fall to zero at 30 years or 3 rating-years apart.

Penalties:

- **Different genres**: up to 40% off when genres don't overlap.
- **Watched**: 20% off in More Like This, 95% in Suggestions rows. A series counts as watched once every episode is.

Every feature can be switched off and every number changed on the settings page. The **Preview** tab shows any title's top results with a line-by-line breakdown, using unsaved settings. It also shows what Jellyfin would show without this plugin, and can score a single pair.

## Meilisearch

Plot and tag similarity need a [Meilisearch](https://www.meilisearch.com) server. Without one, they do nothing.

- By default the plugin reuses the Meilisearch plugin's address and API key.
- It keeps its own two indexes, `jellyfin-similarity-plot` and `jellyfin-similarity-tags`, embedded by a Hugging Face model inside Meilisearch (`Alibaba-NLP/gte-modernbert-base` by default, which needs v1.26+). It doesn't share the Meilisearch plugin's index, because that one is rebuilt after every scan.
- Only new, changed and removed titles are sent. The first sync downloads the model and embeds the whole library, which can take a while.
- If Meilisearch is unreachable, scoring carries on without it and retries after a minute.
- The API key needs to create indexes, change settings, add and delete documents, and search. A key limited to `jellyfin*` covers both indexes.

## Install

### From the plugin repository

In **Dashboard → Plugins → Repositories**, add this URL, then install **Matchmaker** from the catalog:

```
https://github.com/bradbeattie/jellyfin-plugin-matchmaker/releases/latest/download/manifest.json
```

### By hand

1. Stop Jellyfin.
2. Unzip the release into a `Matchmaker_<version>.0` folder in your plugins directory:
   - Docker: `/config/plugins/` (linuxserver images: `/config/data/plugins/`)
   - Windows: `%ProgramData%\Jellyfin\Server\plugins\`

   ```sh
   unzip matchmaker_1.2.2.0.zip -d Matchmaker_1.2.2.0
   ```

   A pull request's build zip already contains the folder.
3. Delete any older `Matchmaker_…` folder.
4. Start Jellyfin.

Settings are stored in `Jellyfin.Plugin.Matchmaker.xml` in the plugin configuration directory, so they survive upgrades.

## Library setup (required)

Providers run in each library's saved order, and later ones stop once enough results are found.

1. In **Dashboard → Libraries**, open a library's **⋯ → Manage library**.
2. Move **Matchmaker** to the top of the similar item providers.
3. Repeat for every movie library and the Series section of every TV library.

The tick box beside Matchmaker has no effect. To turn it off for movies or series, use the plugin's settings page. If Matchmaker finds too few matches, the next provider fills the rest.

## Suggestions tab

Matchmaker also fills the "Because you watched…" and "Because you like…" rows on a movie library's Suggestions tab, with the same scoring and sets. Library provider order doesn't apply here. Anything Matchmaker can't answer, including trailers, goes to Jellyfin's own provider. Untick **Suggestions tab** on the settings page to hand these rows back.

## Limits

- **Memory.** The index lives in RAM: roughly 120 MB per 10,000 movies and series with TMDb's default of 15 actors per title, or about 210 MB with 40. Character names take 30–45% of that; unticking **Characters** drops them. Usage briefly doubles while the index rebuilds after library changes.
- Only movies and series are covered.
- People are matched by name, so two people with the same name count as one.
- If a set member doesn't show, check its ids under **Edit metadata → External IDs**.
- The web details page shows 12 titles.

## How it works

- Two local providers, for movies and series. A local provider returns library items itself, so it can score on people and metadata.
- On first use, the plugin reads every title and its credits into an in-memory index. It rebuilds in the background after library changes, at most once a minute. The viewed title is always read live.
- Each request scores the index in memory, then checks the user's access and watch history.
- Items with the same IMDb, TMDb or TVDb id count as one title. This can be switched off.
- Results aren't cached; settings apply on the next page load.

## Build

With Docker: `./build.sh`. It runs the tests and puts the plugin in `dist/Matchmaker_<version>.0/`.

With the .NET 10 SDK:

```sh
dotnet test  tests/Jellyfin.Plugin.Matchmaker.Tests
dotnet publish src/Jellyfin.Plugin.Matchmaker -c Release -o out   # then take both DLLs from out/
```

## Releases

Versions come from git tags and follow [semver](https://semver.org). Jellyfin uses four parts, so `1.4.2` ships as `1.4.2.0`.

Each push to `main` runs [semantic-release](https://semantic-release.gitbook.io) on the [Conventional Commits](https://www.conventionalcommits.org) since the last tag:

| Commit | Release |
|---|---|
| `fix: …` | patch |
| `feat: …` | minor |
| `feat!: …` or a `BREAKING CHANGE:` footer | major |
| `docs:`, `chore:`, `refactor:`, `test:`, `ci:` … | none |

To release a specific version by hand, run the **Release** workflow from the Actions tab.

## Logging

Index builds and settings changes log at Information. Per-request messages log at Debug under `Jellyfin.Plugin.Matchmaker`.
