# Matchmaker for Jellyfin 12

> [!WARNING]
> This repository is entirely vibecoded: an AI wrote the code, tests and documentation, and a person directed it. No one has reviewed the code line by line. Use it at your own risk.

Matchmaker is a **More Like This** provider for movies and series. It compares titles on what they have in common: cast and crew, characters, plot and tags, genres, studios, collections, year and parental rating. Genres, tags and other lists are compared as a whole, and rare values count for more. Titles that you group into **sets** get a large bonus, so they usually appear first. Titles that you have watched appear lower in the list instead of disappearing.

## Why

Jellyfin 12 has a built-in provider called "Local Genre/Tag". It has these gaps:

- It ignores writers, producers, composers and series creators.
- It ignores year and parental rating.
- It counts every actor the same, whether they are the lead or an extra.
- It counts a common genre like "Drama" as much as a rare tag.
- It ignores TMDb collections.
- It hides watched films entirely.
- For series, it returns random shows that share a genre or tag.

## Manual matches

A set is a group of titles that you decide belong together. You enter sets on the **Manual matches** tab of the settings page:

```yaml
Same story, told twice: [tt1111111, tt2222222]

Lead actor's later role:
  - [tt3333333, tt4444444]   # Film A, Film B
  - tt5555555                # Film C
```

Every title in a set relates to every other title in it. Titles in a nested list relate to the rest of the set but not to each other. In the example above, Film C relates to Films A and B, but A and B don't relate to each other.

Each set member gets a bonus of 100 points by default. You can change it on the **Scoring** tab. A title gets the bonus only once, even if it shares several sets. The watched penalty also reduces the bonus. Set members appear even if their score is below the minimum, but only to users who are allowed to see them.

| Syntax | Meaning |
|---|---|
| `Name: [A, B, C]` | A, B and C all relate to each other. |
| `Name: [A, [B, C]]` | A relates to B and to C. B and C don't relate to each other. |
| One `- id` per line under `Name:` | This is the same as `[ … ]`, and it leaves room for a `# comment` on each line. |
| `tt1234567` or `imdb:tt1234567` | An IMDb id, for a movie or a series. |
| `"tmdb:12345"` | A TMDb movie id. Quote it inside `[ ]`. |
| `"tvdb:123456"` | A TVDb series id. |

Some rules:

- Each set needs a unique name. Names don't affect scoring; they're only there to help you organize. If a name contains `: ` or starts with a YAML special character, put it in quotes.
- Indent with spaces. In the settings box, the Tab key inserts two spaces.
- A `tmdb:` id only matches movies. For series, use IMDb or TVDb ids.
- The older one-line format (`tt1, tt2/tt3  # name`) still works.

The settings page checks your sets as you type. It won't save sets that it can't read.

## Scoring

For each pair of titles of the same type, Matchmaker adds these points:

| What both titles share | Default points | Notes |
|---|---|---|
| A director, writer, series creator or producer | 1 | The points are per shared person. |
| A composer or other crew member | 1 | These credits come only from NFO files. |
| An actor | 1 | Lower billing earns less. The 2nd-billed actor earns 80%, the 5th earns half and the 15th earns about a fifth. |
| A TMDb collection | 20 | |

Matchmaker compares the whole lists of these, and the points are for an exact match:

| What both titles have | Default points | Notes |
|---|---|---|
| Genres | 3 | |
| Tags | 30 | The "Tag importance" table sets how much a tag counts. At 0 a tag is ignored, and at 0.3 it counts 30% of its usual weight. A `*` stands for any text, as in `* director` or `based on *`. A tag written out in full beats a pattern, and a longer pattern beats a shorter one. TMDb's mood keywords, such as "hopeful" or "ominous", count 0.5 unless the table lists them. The "Mood keywords" setting changes that 0.5. |
| Studios or networks | 1 | |
| Collections that you made | 2 | Collections that Jellyfin made from TMDb count as a TMDb collection instead. |
| Original language | 1 | This only counts if the titles already share something else. |
| Production countries | 1 | This only counts if the titles already share something else. TMDb supplies countries for movies but not for series. |

Two titles whose lists match exactly earn the full points, however common the values are. A partial match earns a share. Each value is weighted by the square of its rarity, where rarity is ln((titles + 1) ÷ titles that have it). The share is the square root of the cosine similarity of the two weighted lists. In practice:

- **Rare values count most.** In a library of 200 films with 8 or 9 tags each, one shared tag that 3 films have earns about 70% of the tag points. One shared tag that 100 films have earns under 5%.
- **Values no other title has don't count.** They can never match, so they don't water down a title's other values.
- **More values don't mean more chances.** A title's extra values lengthen its side of the comparison, so a film with 40 tags gains nothing over one with 8 that shares the same tags.

The score breakdown shows one line for each list, such as "Tags: 46% alike (shared: heist, safecracking)", with the rarest shared values first.

Matchmaker also adds these bonuses:

- **People carried over** (up to 10 points): This grows with how much of one title's team also worked on the other. It needs at least 3 shared people. A sequel with the same director, writers and leads scores well here.
- **Characters** (up to 10 points): This compares character names using BM25. Rare names and lead characters count most, and a name like "Bartender" barely counts. Two films about the same detective can match even if their casts differ.
- **Similar plot** and **similar tags** (up to 40 points each): These compare descriptions and tags by meaning. They need Meilisearch, which is described below.
- **Year** (up to 1 point) and **parental rating** (up to 2 points): These only count if the titles already share something else. The points fall to zero at a gap of 30 years, or 3 years of rating age. Ratings are compared as the ages that Jellyfin assigns them, such as 13 for PG-13. Any rating below age 6 counts as 6, so a G film (age 0) and a 7+ film are only 1 year apart.

Matchmaker then applies one penalty:

- **Watched:** A watched title loses 20% of its score in More Like This, and 90% in Suggestions rows. A series counts as watched once you have played every episode.

You can switch off any feature and change any number on the settings page. The **Preview** tab shows the top results for any title, with a line-by-line breakdown of each score. The preview uses your unsaved settings. Below the results, it lists the titles that Jellyfin would show without this plugin and that Matchmaker leaves out, with the same breakdowns. Each card says how the title compares with Jellyfin's own list: "added", "kept" or "dropped". It can also score a single pair of titles. You can look a title up by its name, its details-page link, an IMDb or TMDb link, or an id such as `tt0133093`, `tmdb:603` or `tvdb:121361`. A `tmdb:` id means a movie, as it does in sets. For a series, use its TMDb link or its TVDb id.

The **Scoring** tab has **Export** and **Import** buttons for sharing your weights. Export saves that tab's settings to a JSON file, including any unsaved changes. It includes the set bonus but leaves out the sets themselves, your Meilisearch connection and the **General** tab. Import fills in the Scoring tab from such a file. A setting that the file leaves out keeps its current value. Nothing is stored until you press **Save**.

### Limiting a TMDb collection

When you view a title from a long franchise, the rest of that franchise can fill the whole list. The **Limit titles from the same TMDb collection** setting on the **Scoring** tab prevents this. It's on by default with a limit of 1, and you can choose any number from 0 to 3. Matchmaker picks the collection's titles by release date in this order:

1. The next title after the one you're viewing.
2. The first title in the collection.
3. The title just before the one you're viewing.

If you're viewing the last title, there's no next one, so the first title comes first. A title that fills two of these roles appears once. The chosen titles take the places that the collection's own scores earned, so they only appear if some of the collection would have appeared anyway. The limit only applies to titles in the same TMDb collection as the one you're viewing. The next setting limits the other collections. Titles in your sets are left alone and don't count towards the limit. Titles without a release date or year are never picked.

A franchise that you aren't viewing can also fill the list. For example, a heist film might match every film in a heist franchise. The **Limit titles from each other TMDb collection** setting keeps only the highest-scoring titles from each other collection. It's on by default with a limit of 1. Titles in your sets don't count towards this limit either.

## Meilisearch

Plot and tag similarity need a [Meilisearch](https://www.meilisearch.com) server. Without one, they do nothing.

- By default, Matchmaker uses the address and API key from the Meilisearch plugin's settings.
- Matchmaker keeps two indexes of its own, called `jellyfin-similarity-plot` and `jellyfin-similarity-tags`. A Hugging Face model inside Meilisearch embeds them. The default model is `Alibaba-NLP/gte-modernbert-base`, which needs Meilisearch v1.26 or later. Both indexes use the plot model unless you set a separate tags model. Tag lists are short, so a light model such as `BAAI/bge-small-en-v1.5` can embed them faster with little loss.
- Matchmaker doesn't use the Meilisearch plugin's index. That plugin rebuilds its index after every library scan, which would throw away the embeddings.
- Matchmaker only sends titles that are new, changed or removed. The first sync downloads the model and embeds the whole library, which can take a while.
- If Meilisearch can't be reached, scoring carries on without it. Matchmaker tries again after a minute.
- The API key needs permission to create indexes, change their settings, add and delete documents, and search. A key that is limited to `jellyfin*` covers both indexes.

The **Meilisearch** tab also has a **Show curiosities** button. It lists the 25 pairs of films with the most similar descriptions in your library. Films with the same title, the same TMDb collection or a lead character in common aren't paired. Titles that start with the same series name count as the same. Films that mention the same series in their titles or descriptions aren't paired either. Matchmaker takes the series names from the titles in your library. Leads are the characters of the first five billed actors. Films whose leads play themselves, such as stand-up specials and many documentaries, are left out. It leaves out libraries where Matchmaker is unticked in the similar item providers. The best pairs so far appear while it works through the library.

## Install

### From the plugin repository

In **Dashboard → Plugins → Repositories**, add this URL. Then install **Matchmaker** from the catalog.

```
https://github.com/bradbeattie/jellyfin-plugin-matchmaker/releases/latest/download/manifest.json
```

### Unreleased changes

Each pull request in this repository publishes a preview build to a separate plugin repository. The newest push replaces the previous preview. To test previews on your own server, add this URL as a second repository:

```
https://github.com/bradbeattie/jellyfin-plugin-matchmaker/releases/download/preview/manifest.json
```

A preview's version is the newest release with a build number added, such as `2.3.0.57`. Jellyfin offers each new preview as an update. The next real release outranks every preview, so your server returns to releases once a change is merged and released. To return sooner, remove the preview repository, uninstall Matchmaker and install it again from the catalog. Servers that only use the main repository never see previews.

### By hand

1. Stop Jellyfin.
2. Unzip the release into a `Matchmaker_<version>.0` folder in your plugins directory. The plugins directory is in one of these places:
   - Docker: `/config/plugins/`, or `/config/data/plugins/` for linuxserver images.
   - Windows: `%ProgramData%\Jellyfin\Server\plugins\`

   ```sh
   unzip matchmaker_1.2.2.0.zip -d Matchmaker_1.2.2.0
   ```

   The zip from a pull request's build already contains the folder, so unzip it directly into the plugins directory.
3. Delete any older `Matchmaker_…` folder.
4. Start Jellyfin.

Your settings are stored in `Jellyfin.Plugin.Matchmaker.xml` in the plugin configuration directory, so they survive upgrades.

## Library setup

Each library runs its similar item providers in order. Once enough results are found, the remaining providers don't run, so Matchmaker needs to run first.

The **General** tab of the settings page checks this under **Use for**. If another provider runs before Matchmaker in any movie or TV library, the page names those libraries. Press **Move to top** to fix them all at once. This changes only the provider order, and it takes effect without pressing **Save**.

To change the order yourself:

1. In **Dashboard → Libraries**, open a library's **⋯ → Manage library**.
2. Move **Matchmaker** to the top of the similar item providers.
3. Save the library, even if Matchmaker was already at the top. Jellyfin shows a newly installed provider at the top of a saved order but runs it last until you save.

To turn Matchmaker off for movies or series, use the **General** tab of its settings page. If Matchmaker finds too few matches, the next provider fills the empty slots.

## Reasons in More Like This

On a title's details page, each title in More Like This has a short caption that says why it's there, such as "Shared tags · Shared genres". Point at a title, or move to it with the keyboard, to list its main reasons with their points and its total score. Penalties are in red.

The **Show reasons worth more than** setting on the **General** tab controls which reasons are listed. The default is 2, which hides any reason that adds or takes away 2 points or less. Shared actors, and other people in the same role, are added together first. The total still counts the hidden reasons, so it can differ from the sum of the listed ones. If every reason is hidden, the title still has a caption with its strongest reason. The **Preview** tab always shows every line, but fades the ones that aren't worth more than this setting.

- This works in Jellyfin's web client, and in apps that load the web client from your server. Apps with their own interface, such as the one for Android TV, don't show it.
- Touchscreens show the captions but not the list.
- A title that another provider added has no caption, unless Matchmaker would list it too.
- A title from one of your sets has a blue side and a blue "Manual match" line, as in the **Preview** tab. The set's name is hidden unless you tick **Show set names** on the **General** tab. Every user can then see it.
- Only administrators see the names of the collections that you made. Everyone else sees "Same collection".
- Jellyfin has no official way for a plugin to add to this page, so Matchmaker adds a small script to the web client as the server sends it. It doesn't change any files. A future Jellyfin version could stop the captions from appearing, but More Like This would still work.

To turn this off, untick **Show reasons** on the **General** tab.

## Suggestions tab

A movie library's Suggestions tab has "Because you watched…" and "Because you like…" rows. Matchmaker fills these rows using the same scoring and sets. The library's provider order doesn't apply to them. If Matchmaker can't answer a request, such as one for trailers, Jellyfin's own provider answers it instead. To hand these rows back to Jellyfin, untick **Suggestions tab** on the **General** tab of the settings page.

## Limits

- **Memory:** Matchmaker keeps its index in RAM. It uses roughly 120 MB per 10,000 movies and series when each title has TMDb's default of 15 actors, or about 210 MB with 40 actors. Character names take up 30–45% of that, and unticking **Characters** removes all but the leads. Memory use briefly doubles while the index rebuilds after library changes.
- Matchmaker only covers movies and series.
- People are matched by name, so two different people with the same name count as one person.
- If a set member doesn't appear, check its ids under **Edit metadata → External IDs**.
- The web client's details page shows 12 titles.

## How it works

- Matchmaker has two local providers: one for movies and one for series. A local provider returns library items itself, so it can score titles on people and metadata.
- The first time it's used, Matchmaker reads every title and its credits into an index in memory. After library changes, it rebuilds the index in the background, at most once a minute. It always reads the title being viewed directly from the library.
- For each request, Matchmaker scores the titles in its index. Then it checks which titles the user is allowed to see and which ones they have watched.
- Items that have the same IMDb, TMDb or TVDb id are treated as one title. You can switch this off.
- Matchmaker doesn't cache results, so new settings apply on the next page load.

## Build

If you have Docker, run `./build.sh`. It runs the tests and puts the plugin in `dist/Matchmaker_<version>.0/`.

If you have the .NET 10 SDK, run these commands:

```sh
dotnet test  tests/Jellyfin.Plugin.Matchmaker.Tests
dotnet publish src/Jellyfin.Plugin.Matchmaker -c Release -o out   # then take both DLLs from out/
```

## Releases

Version numbers come from git tags and follow [semver](https://semver.org). Jellyfin expects four parts, so version `1.4.2` ships as `1.4.2.0`.

Each push to `main` runs [semantic-release](https://semantic-release.gitbook.io). It reads the [Conventional Commits](https://www.conventionalcommits.org) since the last tag and picks the next version:

| Commit | Release |
|---|---|
| `fix: …` | patch |
| `feat: …` | minor |
| `feat!: …` or a `BREAKING CHANGE:` footer | major |
| `docs:`, `chore:`, `refactor:`, `test:`, `ci:` … | none |

To release a specific version by hand, run the **Release** workflow from the Actions tab.

## Logging

Index builds and settings changes are logged at the Information level. Messages about each request are logged at the Debug level under `Jellyfin.Plugin.Matchmaker`.
