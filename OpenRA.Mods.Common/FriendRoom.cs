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
using OpenRA.Network;

namespace OpenRA.Mods.Common
{
	public enum FriendRoomStatus { Closed, Opening, Open, Joining, Joined, Failed }

	/// <summary>State of the list of open rooms.</summary>
	public enum FriendRoomListStatus { Searching, Ready, NoRelay }

	/// <summary>A room in the public list. What it says comes from its host, and the room may be gone already.</summary>
	public sealed record ListedFriendRoom(string Code, string Name, int Players, int MaxPlayers, bool HasPassword);

	/// <summary>
	/// A match between friends without a server: one player opens a room, and the others join it with a short
	/// code. This is what the menus see of it; the platform host (OpenRA.Web/SessionTransport.cs) provides the
	/// connection. On platforms that do not, <see cref="Available"/> is false.
	/// </summary>
	public static class FriendRoom
	{
		[FluentReference("player")]
		const string RoomName = "label-friend-room-name";

		[FluentReference]
		const string ErrorBadCode = "notification-friend-room-bad-code";

		[FluentReference]
		const string ErrorNoRelay = "notification-friend-room-no-relay";

		[FluentReference]
		const string ErrorNoRoom = "notification-friend-room-not-found";

		[FluentReference]
		const string ErrorWrongPassword = "notification-friend-room-wrong-password";

		[FluentReference]
		const string ErrorVersion = "notification-friend-room-version";

		[FluentReference]
		const string ErrorStarted = "notification-friend-room-started";

		[FluentReference]
		const string ErrorFull = "notification-friend-room-full";

		[FluentReference]
		const string ErrorNoAnswer = "notification-friend-room-no-answer";

		[FluentReference]
		const string ErrorNoRoute = "notification-friend-room-no-route";

		[FluentReference]
		const string HostLeft = "notification-friend-room-host-left";

		[FluentReference]
		const string ConnectionLost = "notification-friend-room-connection-lost";

		/// <summary>The endpoint names of the two connections the platform host opens. They never reach a socket.</summary>
		public const string HostEndpoint = "friend-room-host";
		public const string GuestEndpoint = "friend-room-guest";

		// Set by the platform host.
		public static Action<string, string> StartServer;
		public static Action<string, string> OpenRoom;
		public static Action<string, string> JoinRoom;
		public static Action CloseRoom;
		public static Action StartRoomList;
		public static Action StopRoomList;

		/// <summary>A room link was opened: <see cref="LinkedCode"/> holds its code.</summary>
		public static event Action OnRoomLink = () => { };

		static string password = "";
		static string name = "";

		public static bool Available => StartServer != null;
		public static FriendRoomStatus Status { get; private set; }

		/// <summary>The code to show, e.g. HK4M-7TRW. It outlives the room, for the message that says it ended.</summary>
		public static string Code { get; private set; } = "";
		public static string Link { get; private set; } = "";

		/// <summary>Why the room could not be opened or joined, as a message for the player.</summary>
		public static string Error { get; private set; }

		/// <summary>True when everybody can find the player's own room in the list of open rooms.</summary>
		public static bool Listed { get; private set; }

		/// <summary>The rooms that chose to be listed, after <see cref="WatchRooms"/>. A new list on every change.</summary>
		public static IReadOnlyList<ListedFriendRoom> Rooms { get; private set; } = [];
		public static FriendRoomListStatus RoomsStatus { get; private set; }

		/// <summary>The code of a room link that no panel has shown yet, or null.</summary>
		public static string LinkedCode { get; private set; }

		/// <summary>True for a connection to a friend's room, or to the player's own.</summary>
		public static bool IsTarget(ConnectionTarget target)
		{
			var host = target.EndPoints[0].Host;
			return host == HostEndpoint || host == GuestEndpoint;
		}

		/// <summary>Starts the match server in this game and opens a room for it. Returns where to connect.</summary>
		/// <param name="map">The UID of the first map.</param>
		/// <param name="roomPassword">What the guests must enter with the code, or empty.</param>
		/// <param name="listed">Show the room (and so its code) to everybody in the list of open rooms.</param>
		public static ConnectionTarget Host(string map, string roomPassword, bool listed)
		{
			name = FluentProvider.GetMessage(RoomName, "player", Game.Settings.Player.Name);
			StartServer(name, map);
			password = roomPassword;
			Listed = listed;
			Reopen();
			return new ConnectionTarget(HostEndpoint, 1);
		}

		/// <summary>Opens the room of the running match server (again, with a new code, after a failure).</summary>
		public static void Reopen()
		{
			Code = Link = "";
			Error = null;
			Status = FriendRoomStatus.Opening;
			OpenRoom(password, Listed ? name : null);
		}

		/// <summary>Looks for the room. <see cref="Status"/> becomes Joined or Failed.</summary>
		public static void Join(string code, string roomPassword)
		{
			Code = Link = "";
			Error = null;
			Listed = false;
			Status = FriendRoomStatus.Joining;
			JoinRoom(code, roomPassword);
		}

		public static ConnectionTarget JoinedTarget => new(GuestEndpoint, 1);

		/// <summary>Leaves the room, or stops looking for it. Nothing happens without one.</summary>
		public static void Leave()
		{
			if (!Available)
				return;

			Status = FriendRoomStatus.Closed;
			Error = null;
			CloseRoom();
		}

		/// <summary>Keeps <see cref="Rooms"/> up to date until <see cref="StopWatchingRooms"/>.</summary>
		public static void WatchRooms()
		{
			SetRooms(FriendRoomListStatus.Searching, []);
			StartRoomList?.Invoke();
		}

		public static void StopWatchingRooms()
		{
			StopRoomList?.Invoke();
		}

		public static string TakeLinkedCode()
		{
			var code = LinkedCode;
			LinkedCode = null;
			return code;
		}

		// Reported by the platform host.
		public static void SetCode(string code, string link)
		{
			Code = code;
			Link = link;
		}

		public static void SetOpen(string code, string link)
		{
			SetCode(code, link);
			Error = null;
			Status = FriendRoomStatus.Open;
		}

		public static void SetJoined()
		{
			Status = FriendRoomStatus.Joined;
		}

		public static void SetFailed(string reason)
		{
			Error = FluentProvider.GetMessage(reason switch
			{
				"bad_code" => ErrorBadCode,
				"no_relay" => ErrorNoRelay,
				"no_room" => ErrorNoRoom,
				"wrong_password" => ErrorWrongPassword,
				"version" => ErrorVersion,
				"started" => ErrorStarted,
				"full" => ErrorFull,
				"no_route" => ErrorNoRoute,
				_ => ErrorNoAnswer,
			});

			Status = FriendRoomStatus.Failed;
		}

		public static void SetRooms(FriendRoomListStatus status, IReadOnlyList<ListedFriendRoom> rooms)
		{
			RoomsStatus = status;
			Rooms = rooms;
		}

		public static void SetLinkedCode(string code)
		{
			LinkedCode = code;
			OnRoomLink();
		}

		/// <summary>What to tell a guest whose connection to the host ended.</summary>
		public static string DisconnectedMessage(bool hostLeft)
		{
			return FluentProvider.GetMessage(hostLeft ? HostLeft : ConnectionLost);
		}
	}
}
