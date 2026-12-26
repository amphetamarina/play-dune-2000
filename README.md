# play-dune-2000

Play Dune2000 (OpenRA) in the browser. Host a match directly there and play with your friends through a short room code.

## Playing with a friend
1. In the main menu, choose **Jogar com amigo** (Play with a Friend), then **Criar sala** (Create Room).
2. The lobby opens with the room code above it, like `HK4M-7TRW`. Send it to your friend, or use **Copiar link** to send
   a link that fills it in.
3. Your friend chooses **Jogar com amigo**, types the code and presses **Entrar** (Join). A room can have a password.
4. Choose the map, factions, colours and teams in the lobby, and start the match when everybody is ready.

To let anybody join, tick **Mostrar na lista de salas abertas** (Show in the list of open rooms) before you create the
room. It then appears under **Salas abertas** (Open Rooms) in the same panel, with your player name, the number of players
and the code, for everybody who opens the game. A room is only listed when its creator asks for it, and leaves the list
when the match starts.

The match runs in the browser tab of the player who created the room: if that tab closes, the match ends for everybody.

There is no game server. The room code works through [Atyha](https://github.com/ngspades/atyha): the two browsers find
each other through public Nostr relays, with an encrypted handshake, and then connect directly over WebRTC. Some strict
networks do not allow direct connections. For those, build with a TURN server (`PLAYRA_TURN` in `build-web.sh`).

Interface is translated to Brazilian Portuguese as I'm using it to play with my family and friends.

## Credit
All credit for the game engine and the Red Alert mod belongs to the OpenRA developers and contributors
([openra.net](https://www.openra.net), [github.com/OpenRA/OpenRA](https://github.com/OpenRA/OpenRA)). This repository
is their engine with the changes a browser needs. It is not affiliated with or endorsed by the OpenRA team.

This port is not an upstream contribution. OpenRA's repository does not accept AI-generated contributions (see its
[AGENTS.md](https://github.com/OpenRA/OpenRA/blob/bleed/AGENTS.md)), and we respect that: the port lives here, as a
separate fork. Please report problems with the browser version here, not to the OpenRA team.

Room codes use [Atyha](https://github.com/ngspades/atyha) 0.2.0, which includes the @noble cryptography libraries by Paul
Miller. Both are under the MIT license ([OpenRA.Web/wwwroot/vendor/atyha](OpenRA.Web/wwwroot/vendor/atyha)).
