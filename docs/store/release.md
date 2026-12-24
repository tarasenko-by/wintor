# Releasing to the Microsoft Store

The Store signs the package itself, so no certificate is needed. Steps in **bold** happen in Partner Center and only
the account owner can do them.

## Once, before the first release

Done on 2026-10-24: the name "Wintor - Torrent Client" is reserved (Store ID `9P7P2DH9P4XN`,
<https://apps.microsoft.com/detail/9P7P2DH9P4XN>), the manifest carries its identity and version 0.2.0.0, and
About links to the Store. Kept here for a future fork or a second app.

1. **Register as an individual developer** at <https://partner.microsoft.com/dashboard> (free for individuals).
2. **Reserve the name**: Apps and games → New product → MSIX or PWA app → "Wintor". If it is taken, pick the new
   name everywhere (manifest, strings `AppDisplayName`, README, TRADEMARKS.md) before going further.
3. **Copy the package identity**: the product → Product management → Product identity. Put its values into
   `src/Wintor.App/Package.appxmanifest`:
   - `Identity Name="…"` ← Package/Identity/Name
   - `Identity Publisher="CN=…"` ← Package/Identity/Publisher
   - `PublisherDisplayName` ← Package/Properties/PublisherDisplayName
4. Put the Store ID (12 characters, e.g. `9N…`) into `SettingsViewModel.StoreProductId`: About then shows the
   Microsoft Store link.
5. In the same commit set `Version="0.2.0.0"` (the development manifest still says 1.0.0.0, while "What's new" and
   the README call this 0.2). Do it together with the new identity: to Windows that is a different app, so the
   development install keeps its data. Lowering the version under the old identity would force a reinstall that
   wipes it.

## Every release

1. Raise `Version` in `Package.appxmanifest` (`major.minor.build.0`; the Store needs the last part 0 and every
   upload higher than the previous one). Add the version's entry to `Wintor.Core/WhatsNew.cs` and its strings.
2. Run the tests (`dotnet test Wintor.sln -p:Platform=x64`) and the UI tests.
3. Build the upload, unsigned, for both architectures:
   ```powershell
   .\tools\store-package.ps1
   ```
   It writes `Wintor.msixupload` (the bundle plus the symbols, which Partner Center uses to name functions in crash
   reports) and `Wintor.msixbundle` (the bundle alone, for step 4 and GitHub).
4. Optional check on a clean machine (Windows Sandbox): sign a copy with a test certificate
   (`winapp package … --generate-cert --install-cert`), install, add a legal torrent, quit from the tray, restart.
5. **Submission**: the product → Start submission.
   - Packages: upload `Wintor.msixupload`.
   - Store listings → English: paste from [listing.md](listing.md), upload the screenshots it names. The other
     languages: paste each from [listings/](listings/) (see "Store listings and localized names" below) — at least
     the release notes, which change every version.
   - Properties: category, privacy policy URL, support contact (all in listing.md).
   - Age ratings: answer the questionnaire as in listing.md.
   - Submission options → notes for certification and the `runFullTrust` justification from listing.md.
   - Pricing and availability: free, all markets.
6. **Submit for certification.** It usually takes from a few hours to three working days. Rejection reasons come
   by e-mail and in Partner Center; fix, raise the version, upload again.
7. After it is live: tag the commit (`git tag v<version>`), push the tag, and attach the same bundle to a GitHub
   release if you also offer it there.

## Store listings and localized names

Store search weighs the product name most, so every listing language gets a name in its own language. Texts:
English in [listing.md](listing.md), the other 11 languages in [listings/](listings/). First done for 0.4.1
(2026-12-06); repeat the paste steps whenever the texts change.

1. **Reserve the names**: the product → Product management → Product identity → Reserve more names. One at a time:

   | Name | For |
   |---|---|
   | Wintor - Torrent Client | English (reserved already) |
   | Wintor – Torrent-Client | German |
   | Wintor – cliente torrent | Spanish |
   | Wintor – client torrent | French and Italian (one name, two listings) |
   | Wintor – klient torrent | Polish |
   | Wintor – cliente de torrent | Portuguese (Brazil) |
   | Wintor — торрент-клиент | Russian |
   | Wintor — торрент-клієнт | Ukrainian |
   | Wintor – Torrent İstemcisi | Turkish |
   | Wintor – トレントクライアント | Japanese |
   | Wintor – 种子下载工具 | Chinese (Simplified) |

   Copy the names from this table: the dashes (–, —) are part of them. If a name is taken, use the alternative the
   language's file gives, or keep the English name for that language.
2. **Start a submission** (a listing-only one is fine: no new package needed) → Store listings. The 12 languages
   come from the package's resources; if one is missing, add it under Manage additional languages.
3. **For each language**: open its listing, pick its product name from the list of reserved names, then paste
   from its file — short description, description, what's new, product features (one per box), keywords (one per
   box) and the screenshot captions. Upload the same English screenshots in the same order.
4. The fields that stay in English (copyright, additional license terms, website, support contact, privacy policy)
   are per listing too: fill them from listing.md, "Other fields", where a listing has them empty.
5. **Submit.** A listing-only submission goes through certification too. If a keyword or name is rejected, write
   the reason into listing.md next to the other keyword bans, so it is not tried again.
6. A few weeks later, check the search ranks on apps.microsoft.com for the main terms of each language (they are
   in the first line of each file's keywords) and note them in listing.md, "Search notes".
