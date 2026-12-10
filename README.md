# AnyFS WordPress source (plugin)

A third-party [AnyFS](https://github.com/fiddyschmitt/AnyFS) source plugin that shows a WordPress site's **public**
content as read-only files, through the WordPress REST API with no sign-in. It works with your own WordPress or a site
hosted on WordPress.com.

```
Site.md                              the site's name, tagline and API address
Posts/2026/2026-03-14 Title.md       each published post, by year, named by the day it was published
Pages/About.md                       each published page
Pages/Services/Services.md           a page with pages below it is a folder holding its own Markdown and theirs
Pages/Services/Consulting.md
Media/2026/03/photo.jpg              the media library, laid out as wp-content/uploads
```

Each post or page is Markdown: title, a few `**Label:** value` lines (dates, author, categories, tags), the cover
image, the body, then approved comments. Images link to the files in `Media/` by relative path, so they open locally.

## Install

1. Download `AnyFS.Sources.WordPress.dll` from the [latest release](../../releases/latest).
2. Put it in the `plugins` folder beside AnyFS's `settings` folder, and restart AnyFS.
3. Choose **WordPress** under Add source and enter the site's address, e.g. `https://blog.example.com`.

Use **Test** on the source to see what was found. Posts, Pages, Media and Comments can each be switched off.

## Build from source

Needs the .NET 10 SDK and an AnyFS checkout beside this repository (`AnyFS.Sdk` is not on NuGet yet):

```
<any folder>/
  AnyFS/              git clone https://github.com/fiddyschmitt/AnyFS   (check out the version you run, e.g. v0.3.0)
  anyfs-wordpress/    this repository
```

```bash
dotnet build anyfs-wordpress.slnx -c Release    # add -p:AnyFSRoot=/path/to/AnyFS/ if it is elsewhere
dotnet test anyfs-wordpress.slnx

# optional: against a real site (read-only GETs)
WP_LIVE_URL=https://blog.example.com dotnet test tests/AnyFS.Sources.WordPress.Tests --filter WordPressLiveTests
```

The DLL is `src/AnyFS.Sources.WordPress/bin/Release/net10.0/AnyFS.Sources.WordPress.dll`. Build against the AnyFS
version you run: the host refuses a plugin built against a newer SDK than its own. GitHub Actions builds and tests on
every push and attaches the DLL to a release when a `v*` tag is pushed.

## Notes

- **Public content only:** no drafts, private posts or password-protected bodies. A section the site keeps to
  signed-in users is left out, and `Site.md` says so.
- **WordPress.com:** the media library needs a sign-in there, so hosted sites have no `Media/` folder and images keep
  their web addresses.
- **Freshness:** the site is re-read in the background after *Read the site again after* minutes (default 10).
- **Limits:** `Media/` holds originals only, not resized copies. Each section is held in memory, which suits sites of
  thousands of posts. No custom post types yet.
- **Built-in later:** the type id, setting names and namespace match what a built-in AnyFS source would use, so it can
  move into AnyFS without breaking existing sources.
