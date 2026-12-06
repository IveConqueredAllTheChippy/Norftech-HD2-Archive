# Third-party notices

BuildArchiver's own code is under the GNU General Public License, version 3 or
(at your option) any later version (see LICENSE). The released programs include
these libraries, each under its own licence, all of which allow being combined
with GPL-3.0 code:

| Library | Licence | Source |
|---|---|---|
| SteamKit2 | LGPL-2.1-only | https://github.com/SteamRE/SteamKit |
| protobuf-net | Apache-2.0 | https://github.com/protobuf-net/protobuf-net |
| ZstdSharp.Port | MIT | https://github.com/oleg-st/ZstdSharp |
| System.IO.Hashing, System.Security.Cryptography.ProtectedData, .NET runtime | MIT | https://github.com/dotnet/runtime |
| Avalonia (GUI only) | MIT | https://github.com/AvaloniaUI/Avalonia |
| SkiaSharp, HarfBuzzSharp (GUI only) | MIT | https://github.com/mono/SkiaSharp |
| Inter font (GUI only) | SIL Open Font License 1.1 | https://github.com/rsms/inter |

## About SteamKit2 and the LGPL

SteamKit2 is used unmodified, as a library. Its source is at the address above.
The released executables bundle it into a single file for convenience; to use a
different or modified SteamKit2, build BuildArchiver from this repository's source
against it (`dotnet publish`, see README). The whole of BuildArchiver's source is
available under the GPL, so this is always possible. The full LGPL-2.1 text is at
https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html.
