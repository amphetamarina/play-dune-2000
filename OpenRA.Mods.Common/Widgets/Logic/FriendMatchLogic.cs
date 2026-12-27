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
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	/// <summary>The panel where a player creates a room for friends, or joins one with its code or from the list of open rooms.</summary>
	[IncludeStaticFluentReferences(typeof(FriendRoom))]
	public class FriendMatchLogic : ChromeLogic
	{
		[FluentReference("code")]
		const string Searching = "label-friend-match-searching";

		[FluentReference]
		const string EnterCode = "label-friend-match-enter-code";

		[FluentReference]
		const string SearchingRooms = "label-friend-match-rooms-searching";

		[FluentReference]
		const string NoRooms = "label-friend-match-rooms-none";

		[FluentReference]
		const string RoomsUnavailable = "label-friend-match-rooms-unavailable";

		[FluentReference]
		const string RoomHasPassword = "label-friend-match-room-password";

		[FluentReference("players", "max")]
		const string RoomPlayers = "label-friend-match-room-players";

		[FluentReference]
		const string Cancel = "button-cancel";

		[FluentReference]
		const string Back = "button-back";

		readonly ModData modData;
		readonly Action onStart;
		readonly Action onExit;
		readonly TextFieldWidget codeField;
		readonly TextFieldWidget joinPasswordField;

		readonly ScrollPanelWidget roomList;
		readonly ScrollItemWidget roomTemplate;

		IReadOnlyList<ListedFriendRoom> shownRooms;
		string status = "";
		bool failed;
		bool joining;

		[ObjectCreator.UseCtor]
		public FriendMatchLogic(Widget widget, ModData modData, Action onStart, Action onExit)
		{
			this.modData = modData;
			this.onStart = onStart;
			this.onExit = onExit;

			var createPasswordField = widget.Get<TextFieldWidget>("CREATE_PASSWORD");
			createPasswordField.IsDisabled = () => joining;
			createPasswordField.OnEscKey = _ => createPasswordField.YieldKeyboardFocus();

			var listed = false;
			var listedCheckbox = widget.Get<CheckboxWidget>("LISTED_CHECKBOX");
			listedCheckbox.IsDisabled = () => joining;
			listedCheckbox.IsChecked = () => listed;
			listedCheckbox.OnClick = () => listed ^= true;

			var createButton = widget.Get<ButtonWidget>("CREATE_BUTTON");
			createButton.IsDisabled = () => joining;
			createButton.OnClick = () => CreateRoom(createPasswordField.Text, listed);
			createPasswordField.OnEnterKey = _ => { createButton.OnClick(); return true; };

			codeField = widget.Get<TextFieldWidget>("CODE");
			codeField.IsDisabled = () => joining;
			codeField.OnEnterKey = _ => { JoinRoom(); return true; };
			codeField.OnEscKey = _ => codeField.YieldKeyboardFocus();

			joinPasswordField = widget.Get<TextFieldWidget>("JOIN_PASSWORD");
			joinPasswordField.IsDisabled = () => joining;
			joinPasswordField.OnEnterKey = _ => { JoinRoom(); return true; };
			joinPasswordField.OnEscKey = _ => joinPasswordField.YieldKeyboardFocus();

			var joinButton = widget.Get<ButtonWidget>("JOIN_BUTTON");
			joinButton.IsDisabled = () => joining;
			joinButton.OnClick = JoinRoom;

			var statusLabel = widget.Get<LabelWidget>("STATUS");
			statusLabel.GetText = () => failed ? "" : status;
			var errorLabel = widget.Get<LabelWidget>("ERROR");
			errorLabel.GetText = () => failed ? status : "";

			var back = FluentProvider.GetMessage(Back);
			var cancel = FluentProvider.GetMessage(Cancel);
			var backButton = widget.Get<ButtonWidget>("BACK_BUTTON");
			backButton.GetText = () => joining ? cancel : back;
			backButton.OnClick = () =>
			{
				if (joining)
				{
					FriendRoom.Leave();
					joining = false;
					status = "";
					codeField.TakeKeyboardFocus();
					return;
				}

				Ui.CloseWindow();
				onExit();
			};

			roomList = widget.Get<ScrollPanelWidget>("ROOM_LIST");
			roomTemplate = roomList.Get<ScrollItemWidget>("ROOM_TEMPLATE");

			var searchingRooms = FluentProvider.GetMessage(SearchingRooms);
			var noRooms = FluentProvider.GetMessage(NoRooms);
			var roomsUnavailable = FluentProvider.GetMessage(RoomsUnavailable);
			var roomsStatus = widget.Get<LabelWidget>("ROOMS_STATUS");
			roomsStatus.IsVisible = () => FriendRoom.Rooms.Count == 0;
			roomsStatus.GetText = () => FriendRoom.RoomsStatus switch
			{
				FriendRoomListStatus.Ready => noRooms,
				FriendRoomListStatus.NoRelay => roomsUnavailable,
				_ => searchingRooms,
			};

			FriendRoom.WatchRooms();
			ShowRooms();
			ShowLinkedCode();
			codeField.TakeKeyboardFocus();
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				FriendRoom.StopWatchingRooms();

			base.Dispose(disposing);
		}

		void ShowRooms()
		{
			shownRooms = FriendRoom.Rooms;
			roomList.RemoveChildren();
			foreach (var room in shownRooms)
			{
				var item = ScrollItemWidget.Setup(roomTemplate, () => codeField.Text == room.Code, () => ChooseRoom(room), () => JoinListedRoom(room));
				item.IsDisabled = () => joining;

				var name = item.Get<LabelWidget>("NAME");
				var nameText = WidgetUtils.TruncateText(room.Name, name.Bounds.Width, Game.Renderer.Fonts[name.Font]);
				name.GetText = () => nameText;

				var playersText = FluentProvider.GetMessage(RoomPlayers, "players", room.Players, "max", room.MaxPlayers);
				item.Get<LabelWidget>("PLAYERS").GetText = () => playersText;

				var passwordText = room.HasPassword ? FluentProvider.GetMessage(RoomHasPassword) : "";
				item.Get<LabelWidget>("PASSWORD").GetText = () => passwordText;
				item.Get<LabelWidget>("ROOM_CODE").GetText = () => room.Code;
				roomList.AddChild(item);
			}
		}

		void ChooseRoom(ListedFriendRoom room)
		{
			if (codeField.Text != room.Code)
				joinPasswordField.Text = "";

			codeField.Text = room.Code;
			codeField.CursorPosition = room.Code.Length;
			failed = false;
			status = "";
			if (room.HasPassword)
				joinPasswordField.TakeKeyboardFocus();
		}

		void JoinListedRoom(ListedFriendRoom room)
		{
			ChooseRoom(room);
			if (!room.HasPassword || joinPasswordField.Text.Length > 0)
				JoinRoom();
		}

		void ShowLinkedCode()
		{
			var code = FriendRoom.TakeLinkedCode();
			if (code == null)
				return;

			codeField.Text = code;
			codeField.CursorPosition = code.Length;
			status = "";
		}

		void CreateRoom(string password, bool listed)
		{
			var map = modData.MapCache.ChooseInitialMap(Game.Settings.Server.Map, Game.CosmeticRandom);
			Connect(FriendRoom.Host(map, password, listed));
		}

		void JoinRoom()
		{
			if (joining)
				return;

			if (string.IsNullOrWhiteSpace(codeField.Text))
			{
				failed = true;
				status = FluentProvider.GetMessage(EnterCode);
				codeField.TakeKeyboardFocus();
				return;
			}

			joining = true;
			failed = false;
			status = "";
			Ui.KeyboardFocusWidget?.YieldKeyboardFocus();
			FriendRoom.Join(codeField.Text, joinPasswordField.Text);
			if (FriendRoom.Status == FriendRoomStatus.Joining)
				status = FluentProvider.GetMessage(Searching, "code", FriendRoom.Code);
		}

		public override void Tick()
		{
			if (shownRooms != FriendRoom.Rooms)
				ShowRooms();

			if (!joining)
			{
				if (FriendRoom.LinkedCode != null)
					ShowLinkedCode();

				return;
			}

			if (FriendRoom.Status == FriendRoomStatus.Failed)
			{
				joining = false;
				failed = true;
				status = FriendRoom.Error;
				codeField.TakeKeyboardFocus();
			}
			else if (FriendRoom.Status == FriendRoomStatus.Joined)
			{
				joining = false;
				Connect(FriendRoom.JoinedTarget);
			}
		}

		void Connect(ConnectionTarget target)
		{
			status = "";
			failed = false;
			Game.RunAfterTick(() => ConnectionLogic.Connect(target, "", OpenLobby, Game.Disconnect));
		}

		void OpenLobby()
		{
			// Close this panel: the lobby takes its place, and opens a fresh one when the player leaves.
			Ui.CloseWindow();

			void OnLobbyExit()
			{
				Game.Disconnect();
				Ui.OpenWindow("FRIEND_MATCH_PANEL", new WidgetArgs
				{
					{ "onStart", onStart },
					{ "onExit", onExit },
				});

				DiscordService.UpdateStatus(DiscordState.InMenu);
			}

			Game.OpenWindow("SERVER_LOBBY", new WidgetArgs
			{
				{ "onStart", onStart },
				{ "onExit", OnLobbyExit },
				{ "skirmishMode", false }
			});
		}
	}
}
