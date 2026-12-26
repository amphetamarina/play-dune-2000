#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using OpenRA.Mods.Common;
using OpenRA.Network;
using OpenRA.Server;

namespace OpenRA.Web
{
	/// <summary>
	/// The session transport of the browser host: no server process, no relay for the game. The host's page
	/// runs the game server in memory (InPageServer), its own client joins it over an in-memory loopback, and
	/// each guest's client reaches it over a WebRTC DataChannel.
	/// </summary>
	/// <remarks>
	/// The page module "playra-room" (playra-room.js) owns the connections and the room code that brings the
	/// players together. The game's menus drive all of it through <see cref="FriendRoom"/>.
	/// </remarks>
	[SupportedOSPlatform("browser")]
	public static partial class SessionTransport
	{
		const string ModuleName = "playra-room";

		// The connected guests of the room this page hosts, by the page's guest id.
		static readonly Dictionary<int, InPageServer.RemoteEnd> Guests = [];

		// On a guest: this page's client end of the connection to the host, and the bytes that arrived before
		// the client was connected.
		static GuestEnd guestEnd;
		static readonly Queue<byte[]> PendingHostBytes = new();

		static bool matchStarted;

		// The players and places last reported for the list of open rooms.
		static (int Players, int MaxPlayers) listing;

		[JSImport("openRoom", ModuleName)]
		private static partial void JsOpenRoom(string password, string listedName, int players, int maxPlayers);

		[JSImport("updateListing", ModuleName)]
		private static partial void JsUpdateListing(int players, int maxPlayers);

		[JSImport("startRoomList", ModuleName)]
		private static partial void JsStartRoomList();

		[JSImport("stopRoomList", ModuleName)]
		private static partial void JsStopRoomList();

		[JSImport("matchStarted", ModuleName)]
		private static partial void JsMatchStarted();

		[JSImport("sendToGuest", ModuleName)]
		private static partial void JsSendToGuest(int guest, [JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> data);

		[JSImport("dropGuest", ModuleName)]
		private static partial void JsDropGuest(int guest);

		[JSImport("joinRoom", ModuleName)]
		private static partial void JsJoinRoom(string code, string password);

		[JSImport("sendToHost", ModuleName)]
		private static partial void JsSendToHost([JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> data);

		[JSImport("closeRoom", ModuleName)]
		private static partial void JsCloseRoom();

		/// <summary>Connects the game's menus and connections to the page. Called before the engine starts.</summary>
		public static void Install()
		{
			NetworkConnection.StreamTransportFactory = Open;
			Game.BrowserDisconnected = FriendRoom.Leave;
			FriendRoom.StartServer = StartServer;
			FriendRoom.OpenRoom = OpenRoom;
			FriendRoom.JoinRoom = JoinRoom;
			FriendRoom.CloseRoom = CloseRoom;
			FriendRoom.StartRoomList = JsStartRoomList;
			FriendRoom.StopRoomList = JsStopRoomList;
		}

		static void StartServer(string name, string map)
		{
			CloseRoom();
			matchStarted = false;
			InPageServer.Start(Game.ModData, name, map ?? "");
		}

		static void OpenRoom(string password, string listedName)
		{
			listing = CountPlayers(InPageServer.Current.Server.LobbyInfo);
			JsOpenRoom(password, listedName, listing.Players, listing.MaxPlayers);
		}

		static (int Players, int MaxPlayers) CountPlayers(Session lobby)
		{
			// Bots take a place too.
			var players = lobby.Clients.Count(c => c.Slot != null);
			var open = lobby.Slots.Count(s => !s.Value.Closed);
			return (players, Math.Max(1, Math.Max(players, open)));
		}

		static void JoinRoom(string code, string password)
		{
			CloseRoom();
			JsJoinRoom(code, password);
		}

		static void CloseRoom()
		{
			// Closes the guests' connections too, through their RemoteEnds.
			InPageServer.Current?.Stop();
			Guests.Clear();
			guestEnd = null;
			PendingHostBytes.Clear();
			JsCloseRoom();
		}

		/// <summary>The transport factory for both ends of a friend room; anything else goes to the relay.</summary>
		static IStreamTransport Open(DnsEndPoint endpoint, IStreamTransportListener listener)
		{
			if (endpoint.Host == FriendRoom.HostEndpoint && InPageServer.Current != null)
				return InPageServer.Current.ConnectLoopback(listener);

			if (endpoint.Host == FriendRoom.GuestEndpoint)
			{
				var end = guestEnd = new GuestEnd(listener);
				end.Open();
				while (PendingHostBytes.Count > 0)
					end.Receive(PendingHostBytes.Dequeue());

				return end;
			}

			return WebSocketTransport.Open(endpoint, listener);
		}

		/// <summary>Runs one frame of the in-page server, if this page is hosting.</summary>
		public static void Tick()
		{
			var server = InPageServer.Current;
			if (server == null)
				return;

			server.Tick();
			if (!matchStarted && server.Server.State == ServerState.GameStarted)
			{
				matchStarted = true;
				JsMatchStarted();
			}

			if (!matchStarted && FriendRoom.Listed)
			{
				var now = CountPlayers(server.Server.LobbyInfo);
				if (now != listing)
				{
					listing = now;
					JsUpdateListing(now.Players, now.MaxPlayers);
				}
			}
		}

		// --- Called by the page: the room. ---

		[JSExport]
		public static void OnRoomOpen(string code, string link) => FriendRoom.SetOpen(code, link);

		/// <summary>The room could not be opened or joined; FriendRoom.SetFailed lists the reasons.</summary>
		[JSExport]
		public static void OnRoomError(string reason) => FriendRoom.SetFailed(reason);

		/// <summary>The code to join was understood, and the search for its room began.</summary>
		[JSExport]
		public static void OnRoomFound(string code, string link) => FriendRoom.SetCode(code, link);

		[JSExport]
		public static void OnJoined() => FriendRoom.SetJoined();

		/// <summary>A room link was opened with the page or while it runs.</summary>
		[JSExport]
		public static void OnRoomLink(string code) => Game.RunAfterTick(() => FriendRoom.SetLinkedCode(code));

		/// <summary>The list of open rooms changed. Five strings for each: code, name, players, places and "1" with a password.</summary>
		[JSExport]
		public static void OnRoomList(string status, [JSMarshalAs<JSType.Array<JSType.String>>] string[] fields)
		{
			var rooms = fields.Chunk(5)
				.Select(f => new ListedFriendRoom(f[0], f[1], int.Parse(f[2], CultureInfo.InvariantCulture), int.Parse(f[3], CultureInfo.InvariantCulture), f[4] == "1"))
				.ToList();

			FriendRoom.SetRooms(status switch
			{
				"ready" => FriendRoomListStatus.Ready,
				"no_relay" => FriendRoomListStatus.NoRelay,
				_ => FriendRoomListStatus.Searching,
			}, rooms);
		}

		// --- Called by the page: the host's connections to its guests. ---

		[JSExport]
		public static void OnGuestReady(int guest)
		{
			var server = InPageServer.Current;
			if (server == null)
			{
				JsDropGuest(guest);
				return;
			}

			var end = new InPageServer.RemoteEnd(data => JsSendToGuest(guest, data), () =>
			{
				Guests.Remove(guest);
				JsDropGuest(guest);
			});

			Guests[guest] = end;

			// The server bans by address (kicking a player), so every guest gets one of its own.
			server.AcceptRemote(end, new IPEndPoint(new IPAddress([127, 1, (byte)(guest >> 8), (byte)guest]), 0));
		}

		[JSExport]
		public static void OnGuestBytes(int guest, byte[] data)
		{
			if (Guests.TryGetValue(guest, out var end))
				end.Receive(data);
		}

		[JSExport]
		public static void OnGuestGone(int guest)
		{
			if (Guests.Remove(guest, out var end))
				end.StreamClosed();
		}

		// --- Called by the page: the guest's connection to the host. ---

		[JSExport]
		public static void OnHostBytes(byte[] data)
		{
			if (guestEnd == null)
				PendingHostBytes.Enqueue(data);
			else
				guestEnd.Receive(data);
		}

		/// <summary>The connection to the host ended: the host left, or the network between the two was lost.</summary>
		[JSExport]
		public static void OnHostGone(bool hostLeft)
		{
			guestEnd?.Closed(hostLeft ? "The host left" : "The connection was lost", FriendRoom.DisconnectedMessage(hostLeft));
		}

		sealed class GuestEnd : IStreamTransport
		{
			readonly IStreamTransportListener listener;
			bool closed;

			public GuestEnd(IStreamTransportListener listener)
			{
				this.listener = listener;
			}

			public void Send(ArraySegment<byte> data)
			{
				if (!closed)
					JsSendToHost(data);
			}

			public void Close()
			{
				if (closed)
					return;

				closed = true;
				JsCloseRoom();
			}

			public void Open()
			{
				if (!closed)
					listener.OnOpen();
			}

			public void Receive(byte[] data)
			{
				if (!closed)
					listener.OnReceive(data);
			}

			public void Closed(string reason, string error)
			{
				if (closed)
					return;

				closed = true;
				listener.OnClose(reason, error);
			}
		}
	}
}
