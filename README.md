# AnyFS WordPress source (plugin)

A third-party [AnyFS](https://github.com/fiddyschmitt/AnyFS) source plugin that shows a WordPress site's **public** content as files,
read-only, through the WordPress REST API with no sign-in. Your own WordPress, or a site hosted on WordPress.com.

```
Site.md                              the site's name, tagline and API address
Posts/2026/2026-03-14 Title.md       each published post, by year, named by the day it was published
Pages/About.md                       each published page
Pages/Services/Services.md           a page with pages below it is a folder holding its own Markdown and theirs
Pages/Services/Consulting.md
Media/2026/03/photo.jpg              the media library, laid out as wp-content/uploads
```

Each post or page is Markdown in the shape AnyFS's other sources use: its address, its title, `**Label:** value`
lines (published, last changed, author, categories, tags, cover image), a rule, the cover image, the body converted
from the rendered HTML, then its approved comments, oldest first, with replies marked.

The cover image and the images in the body link to the original files in `Media/` by a path relative to the document
(`../../Media/2026/03/photo.jpg`), so they open locally in a Markdown viewer or for a tool reading the mount. An image
is matched to its file by Gutenberg's `wp-image-<id>` class, else by its address, any of the resized copies WordPress
made (`photo-768x1024.jpg`) included. Images from other sites keep their addresses. With the Media folder turned off,
covers and images link to the site instead.

## Build, test, install

Needs the .NET 10 SDK and the AnyFS source. `AnyFS.Sdk` is not on NuGet yet, so the plugin builds against an AnyFS
checkout, by default one beside this repository:

```
<any folder>/
  AnyFS/              git clone https://github.com/fiddyschmitt/AnyFS   (the version you run, e.g. git checkout v0.3.0)
  anyfs-wordpress/    this repository
```

To use a checkout somewhere else, pass its path: `dotnet build -p:AnyFSRoot=/path/to/AnyFS/`. The build stops with a
message saying so where the checkout is missing. Build against the AnyFS version you run: the host refuses a plugin built
against a newer SDK than its own.

```bash
dotnet build anyfs-wordpress.slnx -c Release
dotnet test anyfs-wordpress.slnx

# against a real site (read-only GETs), optionally copying the tree out to look at
WP_LIVE_URL=https://blog.example.com WP_LIVE_EXPORT=/tmp/wp-tree \
  dotnet test tests/AnyFS.Sources.WordPress.Tests --filter WordPressLiveTests

# does the trimmed anyfs accept it? (a released anyfs binary, or `dotnet run --project src/AnyFS.App --` in the AnyFS checkout)
anyfs plugin check src/AnyFS.Sources.WordPress/bin/Release/net10.0/AnyFS.Sources.WordPress.dll
```

To install, copy `AnyFS.Sources.WordPress.dll` into the `plugins` folder beside AnyFS's `settings` folder and restart
AnyFS. **WordPress** then appears under Add source.

## How it works

- **Finding the API:** the home page's `Link: <…>; rel="https://api.w.org/"` header, else `/wp-json/`, else
  `/?rest_route=/` (a site without pretty permalinks). A site whose API refuses anonymous readers fails to start with a
  message saying so.
- **WordPress.com:** a hosted site has no API of its own; its home page links to WordPress.com's shared API with the
  site named in the route (`?rest_route=/sites/example.wordpress.com`), and every request then names it
  (`/wp/v2/sites/example.wordpress.com/posts`). WordPress.com keeps the media library to signed-in users, so a hosted
  site has no `Media/` folder. Covers come from the address each post gives (`jetpack_featured_media_url`), and
  images keep their web addresses.
- **Sections kept from anonymous readers:** at start each section is asked for once. One the site keeps to signed-in
  users is left out of the tree, and `Site.md` says so ("Not shown").
- **Reading:** each section (Posts, Pages, Media) is read whole the first time it is opened, 100 items a request, the
  pages after the first 4 at a time. Post bodies come with the list, so every Markdown file's size is exact. Authors,
  categories, tags and comments are read in bulk alongside. A site that hides its users just has no Author line.
- **Freshness:** what was read is used for *Read the site again after* minutes (default 10). After that the next access
  starts a re-read in the background and is answered from the old copy until the new one is in. A failed re-read
  keeps the old copy, marks the source Degraded, and retries in 30 seconds.
- **Links:** Posts and Pages wait for the media library's index (read with the Media section) so their links can
  point into `Media/`. If it can't be read, they keep the site's addresses rather than failing.
- **Media:** sizes come from `media_details.filesize` (WordPress 6.0+). Older uploads get a HEAD request. Files are
  read from the site when opened, spooled to AnyFS's cache.

## Staying movable into AnyFS

Written against `AnyFS.Sdk` alone so it can become a built-in source later:

- Type id `wordpress` and the setting names are what a built-in would use, so existing sources keep working after the
  move. A leftover plugin DLL is then refused as a duplicate, and the built-in wins.
- Namespace and assembly are already `AnyFS.Sources.WordPress`.
- `WpHtml` is a small HTML-to-Markdown converter of its own. A built-in would use `AnyFS.Sources.Common.HtmlMarkdown`
  instead. `Bounded` stands in for `Parallel.ForEachAsync`, and `HttpClientHandler` for `SocketsHttpHandler`: the
  trimmed host carries neither `System.Threading.Tasks.Parallel` nor `System.Net.Security`.
- The move: copy the project to `src/Sources/WordPress/` in AnyFS, reference the SDK normally, and add it to
  `AnyFS.slnx`, `AnyFS.App.csproj` and `BuiltIns.cs`.

## Known limits (first version)

- Public content only: no drafts, private posts or password-protected bodies (a protected post says it is).
- `Media/` holds each upload's original only, not the resized copies. A post's image links to the original, even
  where the site shows a smaller copy.
- A post's file is named by its day in the site's time zone. The `Published:` line is in this computer's time zone, so
  near midnight the two can differ by a day.
- Each section is held in memory whole: fine for sites of thousands of posts. A very large site would want AnyFS's
  `KeptListings` (listings saved on disk, background walks, `modified_after` for changes) instead.
- No custom post types yet (`/wp/v2/types` lists them).
