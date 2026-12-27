// Copyright (c) The OpenRA Developers and Contributors
// This file is part of OpenRA, which is free software. It is made
// available to you under the terms of the GNU General Public License
// as published by the Free Software Foundation, either version 3 of
// the License, or (at your option) any later version. For more
// information, see COPYING.

// Friend rooms: the host's page runs the game server, and the friends join it with a short room code
// (HK4M-7TRW). Atyha (vendor/atyha) turns the code into a WebRTC connection: the two pages find each
// other through public Nostr relays, encrypted with a key only the code gives, and then talk directly.
// The game's bytes travel over Atyha's reliable channel; nothing else goes through the relays.
//
// A host may also list its room in Atyha's public directory: everybody then sees its name, code and number of
// players, and can join without having been sent the code.
//
// This is the page module "playra-room" of SessionTransport.cs. The screens are the game's own: the
// friend match panel and the lobby (FriendMatchLogic, FriendRoomLobbyLogic).

const { hostPeers, joinPeer, listRooms, nostrDirBus, parseDirMessage, LISTER_MIN_POW, parseCode, displayCode, JoinError } = globalThis.Atyha;

// Separates this game's rooms from every other program on the same relays. Builds with different ids
// cannot see each other, so it must never change.
const APP_ID = 'play-dune-2000-10a2d43b758ff9b8';

// A public STUN server only tells each side its own public address; no traffic goes through it.
const STUN_SERVERS = [{ urls: 'stun:stun.l.google.com:19302' }];

// Dune 2000's largest maps have 8 slots: the host and 7 guests. Beyond the slots of the chosen map the
// game server seats guests as spectators.
const MAX_GUESTS = 7;

// How long the host waits for a relay before saying so. The room still opens if one answers later.
const OPEN_TIMEOUT_MS = 15000;

// "disconnected" can recover on its own (a network hiccup); "failed" and "closed" cannot.
const GRACE_MS = 5000;

// A frame of the game can be larger than what some browsers accept in one DataChannel message. The game
// reads a byte stream, so it can be cut anywhere.
const CHUNK_BYTES = 16384;

// The guest says hello until the host's first bytes arrive: the host's server speaks first, and it must
// not do so before the guest listens.
const HELLO_MS = 500;

// The list of open rooms: the hosts answer a new lister within about 2 s, so an empty list means something
// only after this long.
const LIST_ANSWER_MS = 4000;

// The longest room name Atyha lists, in code points. It refuses control characters.
const LISTED_NAME_LENGTH = 32;
const listedName = name => [...name.replace(/\p{Cc}/gu, '')].slice(0, LISTED_NAME_LENGTH).join('');

// The proof of work of each listing message, in bits: the least the listers accept by default. Atyha's own default
// (18) takes four times as long, seconds in which the room is not on the list yet and the lobby loses frame time.
const LISTING_POW = LISTER_MIN_POW;

// Time for what was already sent (e.g. why the server refused a guest) to arrive before the connection goes.
const LINGER_MS = 1500;

// STUN always, plus the TURN relay the build names (data/build.json "turn": { urls, username, credential }),
// which connects players behind strict NATs. The host sends the list to its guests with the encrypted handshake.
const iceServersFor = build => {
	const turn = build && build.turn;
	if (!turn || !turn.urls || !turn.urls.length)
		return STUN_SERVERS;

	return STUN_SERVERS.concat([{ urls: turn.urls, username: turn.username, credential: turn.credential }]);
};

// The link fills in the code and nothing more. The hash is never sent to the web server.
const HASH = '#sala=';
const linkOf = code => `${location.origin}${location.pathname}${HASH}${displayCode(code)}`;

// What the player typed or pasted: a code in any case, with or without the dash, or a whole room link.
const codeOf = text => {
	const at = text.indexOf(HASH);
	return parseCode(at >= 0 ? text.slice(at + HASH.length) : text);
};

// Relays replay the listing messages of the last minute, newest first, so a lister that starts just after a
// room closed hears that it is gone and then its older announcements. Atyha 0.2.0 would list it again for up to
// 75 s: this drops what a host sent before its room was gone (section 11.5 of Atyha's specification, which its
// later versions apply themselves).
const listingBus = (topic, handlers) => {
	const gone = new Map();
	return nostrDirBus()(topic, {
		...handlers,
		message: (content, info) => {
			const m = parseDirMessage(content);
			const key = m && `${m.code} ${info.pubkey}`;
			if (m && m.t === 'gone' && info.pow >= LISTER_MIN_POW)
				gone.set(key, Math.max(info.createdAt, gone.get(key) ?? 0));

			if (m && m.t === 'room' && info.createdAt <= gone.get(key))
				return;

			handlers.message(content, info);
		},
	});
};

function sendBytes(channel, view) {
	if (channel.readyState !== 'open')
		return;

	const bytes = view.slice();
	for (let at = 0; at < bytes.length; at += CHUNK_BYTES)
		channel.send(bytes.subarray(at, at + CHUNK_BYTES));
}

function hangUp(peer) {
	try {
		peer.reliable.close();
	} catch (e) { /* already closed */ }

	setTimeout(() => peer.pc.close(), LINGER_MS);
}

// Calls lost() once, when the other side left (its channel closed) or the network between the two is gone.
function watch(peer, lost) {
	let timer = null;
	let done = false;
	const finish = left => {
		if (done)
			return;

		done = true;
		clearTimeout(timer);
		lost(left);
	};

	peer.pc.addEventListener('connectionstatechange', () => {
		const state = peer.pc.connectionState;
		clearTimeout(timer);
		if (state === 'disconnected')
			timer = setTimeout(() => finish(false), GRACE_MS);
		else if (state === 'failed' || state === 'closed')
			finish(false);
	});

	peer.reliable.addEventListener('close', () => finish(peer.pc.connectionState === 'connected'));
}

// getTransport() returns the exports of OpenRA.Web.SessionTransport; build is data/build.json.
export function createRoomModule(getTransport, build) {
	const ice = iceServersFor(build);

	// Two builds simulate differently, which would desync the match: only the same build may join.
	const version = `${build.version}+${build.commit}`;

	let room = null;
	let openTimer = null;
	let guests = new Map();
	let nextGuest = 1;
	let started = false;
	let listed = false;

	// The rooms this page opened. A relay may still repeat one just after it closed, and the player knows it is gone.
	const ownCodes = new Set();
	let list = null;
	let listTimers = [];

	let joining = null;
	let host = null;

	const addGuest = (owner, peer) => {
		if (room !== owner || guests.size >= MAX_GUESTS) {
			peer.pc.close();
			return;
		}

		const id = nextGuest++;
		let ready = false;
		guests.set(id, peer);
		peer.reliable.onmessage = e => {
			if (guests.get(id) !== peer)
				return;

			if (typeof e.data !== 'string')
				getTransport().OnGuestBytes(id, new Uint8Array(e.data));
			else if (!ready) {
				ready = true;
				getTransport().OnGuestReady(id);
			}
		};

		watch(peer, () => {
			if (guests.get(id) !== peer)
				return;

			guests.delete(id);
			peer.pc.close();
			getTransport().OnGuestGone(id);
		});
	};

	const refusal = meta => {
		if (!meta || meta.version !== version)
			return 'version';

		if (started)
			return 'started';

		return guests.size >= MAX_GUESTS ? 'full' : null;
	};

	const module = {
		// Host: opens a room. OnRoomOpen brings the code once a relay confirmed it.
		// With a name, everybody can find the room in the list of open rooms.
		openRoom(password, name, players, max) {
			module.closeRoom();
			started = false;
			listed = name != null;
			const mine = room = hostPeers({
				app: APP_ID,
				password,
				ice,
				meta: { version },
				admit: refusal,
				listed: listed ? { name: listedName(name), players, max, pow: LISTING_POW } : undefined,
				onOpen: () => {
					if (room !== mine)
						return;

					clearTimeout(openTimer);
					getTransport().OnRoomOpen(displayCode(mine.code), linkOf(mine.code));
				},
				onPeer: peer => addGuest(mine, peer),
			});

			ownCodes.add(mine.code);
			openTimer = setTimeout(() => {
				if (room === mine && !mine.open)
					getTransport().OnRoomError('no_relay');
			}, OPEN_TIMEOUT_MS);
		},

		// Host: the match started, so the code no longer lets anybody in (they are told why).
		matchStarted() {
			started = true;

			// Staying listed costs this page a proof of work every 30 s, which would steal time from the match's
			// frames, and the room has nothing to offer now. Atyha cannot take a room off the list without closing
			// it, which does not touch the players already connected.
			if (listed && room) {
				room.close();
				room = null;
			}
		},

		// Host: the number of players or places of a listed room changed.
		updateListing(players, max) {
			if (listed && room)
				room.setListing({ players, max });
		},

		// Watches the open rooms that chose to be listed, until stopRoomList.
		startRoomList() {
			module.stopRoomList();
			let status = 'searching';
			let rooms = [];
			const report = () => {
				const fields = rooms.filter(r => !ownCodes.has(r.code))
					.flatMap(r => [displayCode(r.code), r.name, `${r.players}`, `${r.max}`, r.password ? '1' : '0']);
				getTransport().OnRoomList(status, fields);
			};

			const settle = next => {
				status = next;
				report();
			};

			let subscribed = false;
			const mine = list = listRooms({
				app: APP_ID,
				bus: listingBus,
				onChange: now => {
					if (list !== mine)
						return;

					rooms = now;
					report();
				},
				log: line => {
					if (subscribed || list !== mine || !line.endsWith(': subscribed'))
						return;

					subscribed = true;
					listTimers.push(setTimeout(() => settle('ready'), LIST_ANSWER_MS));
				},
			});

			listTimers.push(setTimeout(() => {
				if (!subscribed)
					settle('no_relay');
			}, OPEN_TIMEOUT_MS));
		},

		stopRoomList() {
			listTimers.forEach(clearTimeout);
			listTimers = [];
			if (list)
				list.close();

			list = null;
		},

		sendToGuest(id, view) {
			const peer = guests.get(id);
			if (peer)
				sendBytes(peer.reliable, view);
		},

		dropGuest(id) {
			const peer = guests.get(id);
			if (!peer)
				return;

			guests.delete(id);
			hangUp(peer);
		},

		// Guest: joins a room. Ends in OnJoined, or in OnRoomError with one of Atyha's join errors, the host's
		// refusal (version, started, full) or no_route when the two networks cannot reach each other.
		async joinRoom(text, password) {
			module.closeRoom();
			const code = codeOf(text);
			if (!code) {
				getTransport().OnRoomError('bad_code');
				return;
			}

			const attempt = joining = new AbortController();
			getTransport().OnRoomFound(displayCode(code), linkOf(code));
			let peer;
			try {
				peer = await joinPeer({ app: APP_ID, code, password, ice, meta: { version }, signal: attempt.signal });
			} catch (e) {
				if (joining !== attempt)
					return;

				joining = null;
				console.warn('[playra] could not join the room:', e);
				getTransport().OnRoomError(!(e instanceof JoinError) ? 'no_route' : e.code === 'rejected' ? e.message : e.code);
				return;
			}

			// Cancelled while the connection was opening.
			if (joining !== attempt) {
				peer.pc.close();
				return;
			}

			joining = null;
			host = peer;
			const sayHello = () => {
				if (peer.reliable.readyState === 'open')
					peer.reliable.send('hello');
			};

			const hello = setInterval(sayHello, HELLO_MS);
			peer.reliable.onmessage = e => {
				clearInterval(hello);
				if (host === peer && typeof e.data !== 'string')
					getTransport().OnHostBytes(new Uint8Array(e.data));
			};

			watch(peer, left => {
				clearInterval(hello);
				if (host !== peer)
					return;

				host = null;
				peer.pc.close();
				getTransport().OnHostGone(left);
			});

			getTransport().OnJoined();
			sayHello();
		},

		sendToHost(view) {
			if (host)
				sendBytes(host.reliable, view);
		},

		// Leaves whatever this page is in: the room it hosts (the code stops working and the guests are
		// disconnected), the room it joined, or an attempt to join.
		closeRoom() {
			clearTimeout(openTimer);
			if (room)
				room.close();

			room = null;
			for (const peer of guests.values())
				hangUp(peer);

			guests = new Map();

			if (joining) {
				const attempt = joining;
				joining = null;
				attempt.abort();
			}

			if (host) {
				const peer = host;
				host = null;
				hangUp(peer);
			}
		},

		// True while other players depend on this page or this page on them: the page asks before unloading.
		active() {
			return guests.size > 0 || host !== null;
		},
	};

	return module;
}

// A room link (#sala=HK4M-7TRW), opened with the page or followed while it runs, opens the game's join
// panel with the code filled in. The hash is then removed, so that a reload does not bring back an old room.
export function watchRoomLinks(getTransport) {
	const read = () => {
		const code = codeOf(location.hash);
		if (!location.hash.startsWith(HASH))
			return;

		history.replaceState(null, '', location.pathname + location.search);
		if (code)
			getTransport().OnRoomLink(displayCode(code));
	};

	window.addEventListener('hashchange', read);
	read();
}
