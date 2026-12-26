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
using System.Linq;
using OpenRA.Network;
using OpenRA.Primitives;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	/// <summary>The bar above the lobby of a friend room: its code, to send to friends, and who it is waiting for.</summary>
	public class FriendRoomLobbyLogic : ChromeLogic
	{
		[FluentReference]
		const string Opening = "label-friend-room-opening";

		[FluentReference]
		const string Waiting = "label-friend-room-waiting";

		[FluentReference]
		const string WaitingListed = "label-friend-room-waiting-listed";

		[FluentReference("count")]
		const string Players = "label-friend-room-players";

		[FluentReference]
		const string Copied = "label-friend-room-copied";

		[FluentReference]
		const string CopyFailed = "label-friend-room-copy-failed";

		const int CopyMessageMilliseconds = 2500;

		string copyMessage;
		long copyMessageUntil;

		[ObjectCreator.UseCtor]
		public FriendRoomLobbyLogic(Widget widget, OrderManager orderManager)
		{
			var opening = FluentProvider.GetMessage(Opening);
			var waiting = FluentProvider.GetMessage(FriendRoom.Listed ? WaitingListed : Waiting);
			var players = new CachedTransform<int, string>(count => count < 2 ? waiting : FluentProvider.GetMessage(Players, "count", count));

			static bool Failed() => FriendRoom.Status == FriendRoomStatus.Failed;
			static bool HasCode() => FriendRoom.Status is FriendRoomStatus.Open or FriendRoomStatus.Joined;

			var codeTitle = widget.Get("CODE_TITLE");
			codeTitle.IsVisible = HasCode;

			var code = widget.Get<LabelWidget>("CODE");
			code.IsVisible = HasCode;
			code.GetText = () => FriendRoom.Code;

			var status = widget.Get<LabelWidget>("STATUS");
			status.IsVisible = () => !Failed();
			status.GetText = () =>
			{
				if (copyMessage != null && Game.RunTime < copyMessageUntil)
					return copyMessage;

				return HasCode() ? players.Update(orderManager.LobbyInfo.Clients.Count(c => c.Bot == null)) : opening;
			};

			var error = widget.Get<LabelWidget>("ERROR");
			error.IsVisible = Failed;
			error.GetText = () => FriendRoom.Error ?? "";

			var copyCode = widget.Get<ButtonWidget>("COPY_CODE_BUTTON");
			copyCode.IsVisible = HasCode;
			copyCode.OnClick = () => Copy(FriendRoom.Code);

			var copyLink = widget.Get<ButtonWidget>("COPY_LINK_BUTTON");
			copyLink.IsVisible = HasCode;
			copyLink.OnClick = () => Copy(FriendRoom.Link);

			var retry = widget.Get<ButtonWidget>("RETRY_BUTTON");
			retry.IsVisible = Failed;
			retry.OnClick = FriendRoom.Reopen;
		}

		async void Copy(string text)
		{
			bool copied;
			try
			{
				copied = await Game.BrowserCopyText(text);
			}
			catch (Exception e)
			{
				Log.Write("debug", $"Copying the room code failed: {e}");
				copied = false;
			}

			copyMessage = FluentProvider.GetMessage(copied ? Copied : CopyFailed);
			copyMessageUntil = Game.RunTime + CopyMessageMilliseconds;
		}
	}
}
