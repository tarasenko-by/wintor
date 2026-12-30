# Wintor privacy policy

_Last updated: December 30, 2026_

Wintor is a BitTorrent client. It is open source (GPL-3.0-or-later); you can read exactly what it does at
<https://github.com/tarasenko-by/wintor>.

## What Wintor does not do

- **No telemetry, analytics, crash reporting or ads.** Wintor does not send anything about you or your use of it to
  its authors or to anyone else.
- **No accounts.** There is nothing to sign in to.
- **No content catalog or search.** Wintor only downloads what you add yourself.

## What stays on your device

Your settings, the list of torrents, their progress and resume data are stored in Wintor's own folder on your PC
(`%LOCALAPPDATA%\Packages\…\LocalState`). They never leave your device and are removed when you uninstall Wintor.
Downloaded files are saved in the folder you choose.

## What the BitTorrent protocol shares

Downloading and sharing torrents means connecting to other computers. This is how BitTorrent works, in every
client:

- **Peers** you exchange data with see your IP address and which pieces of the torrent you have.
- **Trackers** listed in a torrent, and the **DHT** network, learn your IP address, your listening port and which
  torrents you take part in.
- With **UPnP / NAT-PMP**, Wintor asks your router to open the listening port shown in Settings.

**Play while downloading** serves the file to your media player over a link on your own PC
(`http://127.0.0.1:…`). It listens only on that local address, not on your network, and answers only the random link
it gave the player.

If you add a **feed**, Wintor asks its site for news from time to time, and downloads `.torrent` files from the addresses
the feed gives. Those sites see your IP address, as when you visit them. Requests go through the same network adapter or
proxy as your torrents, and none are sent while it is not connected. Feeds, rules and what was already downloaded from
them are stored only on your device. An address with your personal key is stored there as you entered it; Wintor never
writes it to its log.

Wintor talks only to the peers, trackers and DHT nodes of the torrents you add, and to the sites of the feeds you add. If you need your IP address hidden,
use a VPN you trust; Wintor itself does not hide it. In Settings → Connection you can tie torrents to the VPN's
network adapter: when it disconnects, torrents stop instead of using another network. There you can also send torrents
through a SOCKS5 proxy: they stop when it does not answer. The proxy's operator sees which trackers and peers Wintor
connects to, and SOCKS5 sends your user name and password to the proxy unencrypted. The adapter's name, the proxy's
address and user name and your IP filter list are stored only on your device; Windows keeps the proxy's password in its
Credential Manager (Web Credentials, "Wintor SOCKS5 proxy"). It stays there when you uninstall Wintor: to remove it,
clear the password box in Settings first, or delete the entry in Credential Manager.

## Links

Links in Wintor (GitHub, Microsoft Store, this policy) open in your browser, where those sites' own policies apply.
Windows notifications ("download finished") are shown by Windows on your device.

## Your responsibility

Download and share only content you have the right to — for example Linux distributions, open-source software and
public-domain or Creative Commons works.

## Contact

Questions about this policy: open an issue at <https://github.com/tarasenko-by/wintor/issues>. Security problems:
see [SECURITY.md](../SECURITY.md).
