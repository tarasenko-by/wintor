# Localized Store listings

One file per Store listing language. The English master is [../listing.md](../listing.md): it has the search notes,
the keyword bans and the fields that are not translated (category, URLs, age rating, certification notes).
Partner Center steps: [../release.md](../release.md), "Store listings and localized names".

| Language | File | Product name to reserve | Wording |
|---|---|---|---|
| English | [../listing.md](../listing.md) | Wintor - Torrent Client (reserved) | Source |
| German | [de-DE.md](de-DE.md) | Wintor – Torrent-Client | Native read-through welcome |
| Spanish (Spain) | [es-ES.md](es-ES.md) | Wintor – cliente torrent | Native read-through welcome |
| French | [fr-FR.md](fr-FR.md) | Wintor – client torrent | Native read-through welcome |
| Italian | [it-IT.md](it-IT.md) | Wintor – client torrent (shared with French) | Native read-through welcome |
| Japanese | [ja-JP.md](ja-JP.md) | Wintor – トレントクライアント | **Needs native review** |
| Polish | [pl-PL.md](pl-PL.md) | Wintor – klient torrent | Native read-through welcome |
| Portuguese (Brazil) | [pt-BR.md](pt-BR.md) | Wintor – cliente de torrent | Native read-through welcome |
| Russian | [ru-RU.md](ru-RU.md) | Wintor — торрент-клиент | Reviewed |
| Turkish | [tr-TR.md](tr-TR.md) | Wintor – Torrent İstemcisi | **Needs native review** |
| Ukrainian | [uk-UA.md](uk-UA.md) | Wintor — торрент-клієнт | Native read-through welcome |
| Chinese (Simplified) | [zh-Hans.md](zh-Hans.md) | Wintor – 种子下载工具 | **Needs native review** |

Rules for every file:

- Same sections as the master, same facts. Do not promise what the English listing does not.
- The first ~200 characters of the description name the local search phrases for "torrent client",
  "torrent downloader" and "magnet links", and say "open source".
- Keywords: 7 phrases people really type in that language, each ≤40 characters, ≤21 words in all. The bans in the
  master apply in translation too: no product names, no "Windows 11", no "free" ("kostenlos", «бесплатно»,
  "gratis", "ücretsiz", 免费, 無料…), no "bittorrent". Latin-script terms such as "torrent client" may be mixed in
  where people search in English (Japanese, Chinese).
- What's new uses the app's own `WhatsNew_*` strings from that language's `Resources.resw`, so the Store and the
  app say the same thing.
- A name is reserved once per product, so two languages with the same name share one reservation (French and
  Italian: "Wintor – client torrent").
