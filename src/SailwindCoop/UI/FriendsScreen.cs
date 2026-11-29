using System.Collections.Generic;
using Steamworks;
using SailwindPlayerModel;
using UnityEngine;
using SailwindCoop.Networking;

namespace SailwindCoop.UI
{
    /// <summary>
    /// (v0.3.0) "Friends playing now" - who else is at sea, and the two things you can do about it:
    /// ask to come aboard, or let someone aboard.
    ///
    /// WHY THIS EXISTS RATHER THAN THE STEAM OVERLAY. The host's Invite button used to call
    /// SteamFriends.OpenGameInviteOverlay, which is fine right up until the overlay is switched off - and
    /// then it does nothing at all, silently, which is exactly what several players reported. Inviting from
    /// here calls Lobby.InviteFriend directly, so it works with the overlay disabled, and it shows who is
    /// actually in Sailwind instead of the player's entire friends list.
    ///
    /// THE ASYMMETRY IT FIXES. Until now co-op could only ever start with the host thinking of you first;
    /// there was no way to say "I would like to sail with you" from inside the game. Rich presence provides
    /// that without reopening the lobby to strangers - see <see cref="CoopPresence"/> for why the lobby
    /// stays private and what is and is not published.
    ///
    /// The screen borrows CharacterScreen's rules wholesale, because they were the hard-won ones: it refuses
    /// to exist outside a cursor menu, closes itself the moment that stops being true, consumes all three
    /// vanilla pause keys, and hides the world-space parchment while it is up so a click cannot fall through
    /// to Quit Game underneath.
    /// </summary>
    public static class FriendsScreen
    {
        private static bool _open;
        /// <summary>Whether this screen was opened from the PAUSE menu (and so should put it back on close),
        /// rather than from the title menu, where there is nothing behind us to restore.</summary>
        private static bool _reopenPauseOnClose;
        private static Vector2 _scroll;
        // (v0.7.0) The panel, title, labels, buttons, tabs and scroll bar come from Player Model's SailwindUi,
        // the same styles the character screen draws with, at the same UI scale. Only the two below are this
        // screen's own, and they are made again whenever the kit rebuilds its styles.
        private static GUIStyle _band, _name;
        private static Texture2D _bandTex;
        private static int _build = -1;
        private static readonly string[] _tabLabels = new string[2];
        private static int _keyConsumedFrame = -1;
        /// <summary>Title-menu buttons we switched off while this screen covers them. See SuppressMenuButtons.</summary>
        private static readonly List<GoPointerButton> _suppressed = new List<GoPointerButton>();

        public static bool IsOpen { get { return _open; } }

        /// <summary>True if this screen swallowed a pause key this frame - see CharacterScreen for the
        /// frozen-world failure this prevents.</summary>
        public static bool ConsumedPauseKeyThisFrame { get { return _keyConsumedFrame == Time.frameCount; } }

        /// <summary>The two pages this screen shows: friends in the game, or invites waiting for an answer.
        /// One screen rather than two, because every rule above (cursor menu, pause keys, the parchment and
        /// title buttons underneath) applies to both the same way.</summary>
        private enum Page { Friends, Invites }
        private static Page _page;
        // A tab click lands here and takes effect on the next Layout event. Switching mid-event drew controls the
        // Layout pass never measured, and Unity threw "Getting control N's position" for that event.
        private static Page? _pendingPage;

        /// <summary>
        /// Opens on Invites when any are waiting (the button's count is what drew the click), otherwise on
        /// Friends. Invites are a tab of this screen, and only while not in a lobby; joining empties the list.
        /// </summary>
        public static void Open() { Open(InviteCount() > 0 && !Plugin.IsMultiplayer ? Page.Invites : Page.Friends); }

        private static int InviteCount()
        {
            var lm = Plugin.LobbyManager;
            return lm != null && lm.Invites != null ? lm.Invites.Count : 0;
        }

        public static void OpenInvites() { Open(Page.Invites); }

        private static void Open(Page page)
        {
            try
            {
                if (!GameState.inCursorMenu)
                {
                    Plugin.Log.LogWarning("[Friends] Refused to open outside a cursor menu.");
                    return;
                }
                _page = page;
                _pendingPage = null;
                _scroll = Vector2.zero;
                _open = true;
                // (v0.3.0) Remember whether we are covering the PAUSE parchment, so closing restores only
                // what was actually there. See ForceClose.
                _reopenPauseOnClose = SailwindPlayerModel.ModPauseMenu.IsOpen;
                SailwindPlayerModel.ModPauseMenu.Hide();
                SuppressMenuButtons();
                // The presence sweep skips its work when nothing would read it, and this screen opening is
                // precisely that "something" - so ask for a fresh one now rather than showing a list up to
                // one heartbeat out of date.
                CoopPresence.RequestSweep();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[Friends] Open failed: " + e.Message); }
        }

        /// <summary>
        /// (v0.3.0) Restores the pause parchment ONLY if this screen was covering it.
        ///
        /// This used to reopen it whenever GameState.inCursorMenu was true, which was a sound proxy for
        /// "the player came from the pause menu" for exactly as long as the pause menu was the only way in.
        /// The title menu is also a cursor menu, so once a Friends button appeared there, closing this
        /// screen drew the in-game pause parchment on top of the main menu - two menus at once, neither of
        /// which the player asked for.
        /// </summary>
        public static void ForceClose()
        {
            if (!_open) return;
            _open = false;
            bool restore = _reopenPauseOnClose;
            _reopenPauseOnClose = false;
            RestoreMenuButtons();
            try { if (restore && GameState.inCursorMenu) SailwindPlayerModel.ModPauseMenu.Reopen(); }
            catch (System.Exception e) { Plugin.Log.LogWarning("[Friends] Could not restore the pause menu: " + e.Message); }
        }

        /// <summary>
        /// (v0.3.0) Switch off the world-space menu buttons underneath this screen.
        ///
        /// An IMGUI window is drawn, not raycast. MouseButtonPointer.FixedUpdate keeps casting the mouse at
        /// layer 5 for as long as GameState.inCursorMenu is true, and inCursorMenu is exactly the condition
        /// this screen requires to open, so nothing about drawing a panel over the parchment stops a click
        /// from reaching what is behind it. Vanilla's only suppressor is GoPointerButton.unclickable.
        ///
        /// From the pause menu, hiding the co-op panel was enough, because that panel IS the parchment there.
        /// The title menu is a different situation: SailwindPlayerModel.ModPauseMenu.Hide() is a no-op, and vanilla's own
        /// 'start UI' stays live behind us. A click on a friend row landing over Continue starts loading the
        /// player's solo save behind a Friends panel that is still drawn; over Quit Game it opens the confirm
        /// prompt; over New Game it tears the title menu down.
        ///
        /// Only buttons that are ACTIVE AND ALREADY CLICKABLE are recorded, so restoring is unambiguously
        /// "put these back to clickable" - vanilla suppresses these itself during menu animations, and a
        /// blanket restore would fight that. We stay off the GameObject's active state entirely: vanilla
        /// FadeStartMenu owns it, and TitleJoinManager.HideStartUI deliberately deactivates it during a join.
        /// </summary>
        private static void SuppressMenuButtons()
        {
            if (_suppressed.Count > 0) return; // already covering something; don't double-record
            try
            {
                var sm = Object.FindObjectOfType<StartMenu>();
                if (sm == null) return;
                foreach (var b in sm.GetComponentsInChildren<GoPointerButton>(false))
                {
                    if (b == null || b.unclickable) continue;
                    b.unclickable = true;
                    _suppressed.Add(b);
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[Friends] Could not suppress the menu underneath: " + e.Message); }
        }

        private static void RestoreMenuButtons()
        {
            if (_suppressed.Count == 0) return;
            try
            {
                for (int i = 0; i < _suppressed.Count; i++)
                    if (_suppressed[i] != null) _suppressed[i].unclickable = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[Friends] Could not restore the menu underneath: " + e.Message); }
            finally { _suppressed.Clear(); }
        }

        /// <summary>Drive from Plugin.Update. Cheap no-op while closed.</summary>
        public static void Tick()
        {
            if (!_open) return;
            try
            {
                if (!GameState.inCursorMenu) { ForceClose(); return; }
                if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.F10) ||
                    Input.GetKeyDown(KeyCode.JoystickButton6))
                {
                    _keyConsumedFrame = Time.frameCount;
                    ForceClose();
                }
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning("[Friends] Tick failed, closing: " + e.Message);
                ForceClose();
            }
        }

        private static void EnsureStyles()
        {
            SailwindUi.Ensure();
            if (_band != null && _name != null && _bandTex != null && _build == SailwindUi.Build) return;
            _build = SailwindUi.Build;
            if (_bandTex == null) _bandTex = SailwindSkin.SolidTexture(new Color(0f, 0f, 0f, 0.10f));

            // (v0.3.1) wordWrap, because Steam names are as long as their owner wants them to be.
            // Without it a name like "Salvatore da Monferrato" runs off the panel and is simply cut.
            _name = new GUIStyle(SailwindUi.Label) { fontStyle = FontStyle.Bold, wordWrap = true };

            _band = new GUIStyle(GUI.skin.box)
            {
                padding = SailwindUi.Offset(10, 10, 8, 8), margin = SailwindUi.Offset(4, 4, 4, 4), alignment = TextAnchor.UpperLeft,
            };
            _band.normal.background = _bandTex;
        }

        private static float Px(float referencePx) { return SailwindUi.Px(referencePx); }

        public static void Draw()
        {
            if (!_open) return;
            EnsureStyles();

            float w = Mathf.Min(Screen.width - Px(40f), Px(720f));
            float h = Mathf.Min(Screen.height * 0.9f, Px(700f));
            float x = (Screen.width - w) * 0.5f;
            float y = (Screen.height - h) * 0.5f;

            GUI.depth = 0;
            using (SailwindUi.UseSkin())
            {
                GUILayout.BeginArea(new Rect(x, y, w, h), SailwindUi.Panel);
                if (_pendingPage.HasValue && Event.current.type == EventType.Layout)
                {
                    _page = _pendingPage.Value;
                    _pendingPage = null;
                    _scroll = Vector2.zero;
                }
                if (Plugin.IsMultiplayer) _page = Page.Friends;
                SailwindUi.TitleBand(_page == Page.Invites ? "Invites" : "Friends playing now");
                GUILayout.Space(Px(8f));

                if (!Plugin.IsMultiplayer)
                {
                    int n = InviteCount();
                    _tabLabels[0] = "Friends";
                    _tabLabels[1] = n > 0 ? "Invites (" + n + ")" : "Invites";
                    int shown = _page == Page.Friends ? 0 : 1;
                    int picked = SailwindUi.TabStrip(shown, _tabLabels, Px(150f));
                    if (picked != shown) _pendingPage = picked == 0 ? Page.Friends : Page.Invites;
                }

                _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));

                if (_page == Page.Invites)
                {
                    DrawInvites();
                }
                else
                {
                    DrawIncomingRequests();
                    DrawOutstandingAsk();
                    DrawFriendList();
                }

                SailwindUi.EndScrollView();

                GUILayout.Space(Px(6f));
                GUILayout.BeginHorizontal();
                GUILayout.Label(FooterHint(), SailwindUi.Small);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Done  (Esc)", SailwindUi.Button, GUILayout.Width(Px(150f)))) ForceClose();
                GUILayout.EndHorizontal();
                GUILayout.EndArea();
            }
        }

        /// <summary>
        /// (v0.3.1) Trim a Steam name to fit inside a button. Only for BUTTONS - labels wrap instead, so
        /// the full name is always readable somewhere on the panel. Breaks on a space when there is one
        /// near the limit, so "Salvatore da Monferrato" becomes "Salvatore da..." rather than a word cut
        /// mid-syllable.
        /// </summary>
        private static string Shorten(string name, int max)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= max) return name ?? "";
            int cut = name.LastIndexOf(' ', Mathf.Min(max, name.Length - 1));
            if (cut < max / 2) cut = max;
            return name.Substring(0, cut).TrimEnd() + "...";
        }

        private static string FooterHint()
        {
            if (Plugin.IsHost) return "Only you can let anyone aboard.";
            if (Plugin.IsMultiplayer) return "The captain decides who comes aboard.";
            return "Co-op sessions are invite-only.";
        }

        // --- sections ------------------------------------------------------------------------------------

        private static void DrawInvites()
        {
            var lm = Plugin.LobbyManager;
            var invites = lm != null ? lm.Invites : null;
            if (invites == null || invites.Count == 0)
            {
                GUILayout.Label("No invites right now.", SailwindUi.Label);
                GUILayout.Label("When someone invites you to their co-op voyage, it waits here until you join or " +
                                "turn it down.", SailwindUi.Small);
                return;
            }

            // Joining, declining or ignoring changes the live list, so note the click and act after the loop.
            SteamLobbyManager.PendingInvite join = null, decline = null, ignore = null;

            // Newest first: Steam replays old invites at launch, and the one just sent is the one wanted.
            for (int i = invites.Count - 1; i >= 0; i--)
            {
                var inv = invites[i];
                GUILayout.BeginVertical(_band);
                GUILayout.BeginHorizontal();
                DrawAvatar(inv.SenderId);
                GUILayout.BeginVertical();
                GUILayout.Label(inv.SenderName, _name);
                GUILayout.Label(DescribeInvite(inv), SailwindUi.Small);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                GUILayout.BeginVertical();
                GUILayout.Space(Px(6f));
                if (GUILayout.Button("Join", SailwindUi.Button, GUILayout.Width(Px(140f)))) join = inv;
                if (GUILayout.Button("Not now", SailwindUi.Button, GUILayout.Width(Px(140f)))) decline = inv;
                // For good: someone who keeps inviting and should not.
                if (GUILayout.Button("Ignore", SailwindUi.Button, GUILayout.Width(Px(140f)))) ignore = inv;
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.Space(Px(6f));
            }

            if (decline != null) lm.DeclineInvite(decline);
            if (ignore != null)
            {
                lm.IgnoreInviter(ignore);
                Plugin.Notify("You won't get invites from " + ignore.SenderName + " again.", 5f);
            }
            if (join != null)
            {
                ForceClose();
                // Unpause before joining. ForceClose puts the pause parchment back, which leaves the world
                // frozen, and a join that starts at timeScale 0 never finishes - see the shared pause menu ResumeGame.
                //
                // ONLY IN-GAME, and this is not a tidy-up. ResumeGame routes to vanilla SettingsToGame, which
                // is the UNPAUSE path and assumes a pause happened: it writes `Time.timeScale =
                // unpausedTimescale`, a field assigned nowhere but GameToSettings. At the title menu that
                // pause never happened, so the field is still its default 0 - and SettingsToGame also calls
                // DisableStartMenu. Accepting from the title screen therefore froze the game and hid the
                // menu, then TitleJoinManager's LoadGame parked forever on the first scaled WaitForSeconds
                // inside LoadGameAnimation, which sits before GameState.playing is ever set. The player was
                // left on a dead menu until the 45s "Load timed out".
                if (GameState.playing) SailwindPlayerModel.ModPauseMenu.ResumeGame();
                if (Plugin.EnsureCoopReady()) lm.AcceptInvite(join);
            }
        }

        /// <summary>What we know about the voyage behind an invite, from the sender's rich presence.</summary>
        private static string DescribeInvite(SteamLobbyManager.PendingInvite inv)
        {
            var friends = CoopPresence.Friends;
            for (int i = 0; i < friends.Count; i++)
            {
                var f = friends[i];
                if (f == null || f.LobbyId != inv.LobbyId.Value) continue;
                string crew = string.IsNullOrEmpty(f.Crew) ? "" : " (" + f.Crew + ")";
                return (f.Id == inv.SenderId && f.IsCaptain ? "Captain of this voyage" : "Sailing on this voyage") + crew + ".";
            }
            if (CoopPresence.AnswersOurRecentAsk(inv.LobbyId.Value)) return "Said yes to your request to come aboard.";
            // Steam only shares what Steam friends are doing, so for anyone else there is nothing to go on.
            bool friend = false;
            try { friend = new Friend(inv.SenderId).IsFriend; } catch { }
            return friend ? "Not in Sailwind right now, so this voyage may have ended."
                          : "Steam does not show whether this voyage is still going.";
        }

        private static void DrawIncomingRequests()
        {
            if (!Plugin.IsHost) return;
            var requests = CoopPresence.Requests;
            if (requests.Count == 0) return;

            // Accepting or dismissing removes the entry, and CoopPresence hands out its LIVE list rather than
            // a copy - so acting inside the loop would mutate the collection being enumerated and throw
            // mid-draw. Note what was clicked, act once the loop is done.
            SteamId accept = default(SteamId), dismiss = default(SteamId);
            bool doAccept = false, doDismiss = false;

            GUILayout.Label("Asking to come aboard", _name);
            GUILayout.Label("Only people on your own Steam friends list can ask - Steam does not let us "
                            + "see anyone else.", SailwindUi.Small);
            for (int i = 0; i < requests.Count; i++)
            {
                var r = requests[i];
                GUILayout.BeginVertical(_band);
                GUILayout.BeginHorizontal();
                DrawAvatar(r.Id);
                GUILayout.BeginVertical();
                GUILayout.Label(r.Name, _name);
                // Everyone who can reach this prompt is on our own friends list, because Steam only
                // replicates rich presence between friends - so the "this person is a stranger to you"
                // warning that used to sit here could never render. The honest version of that thought is
                // the limitation itself, stated once at the top of the section rather than per row.
                GUILayout.Label("On your Steam friends list.", SailwindUi.Small);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                GUILayout.BeginVertical();
                GUILayout.Space(Px(6f));
                if (GUILayout.Button("Let aboard", SailwindUi.Button, GUILayout.Width(Px(140f)))) { accept = r.Id; doAccept = true; }
                if (GUILayout.Button("Not now", SailwindUi.Button, GUILayout.Width(Px(140f)))) { dismiss = r.Id; doDismiss = true; }
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.Space(Px(6f));
            }
            if (doAccept) CoopPresence.AcceptRequest(accept);
            if (doDismiss) CoopPresence.DismissRequest(dismiss);
            GUILayout.Space(Px(8f));
        }

        private static void DrawOutstandingAsk()
        {
            ulong asked = CoopPresence.OutstandingAskLobby;
            if (asked == 0UL) return;

            GUILayout.BeginVertical(_band);
            GUILayout.Label("Waiting on " + (CoopPresence.OutstandingAskHostName ?? "the captain") + ".", _name);
            GUILayout.Label("They will see your request when they next open their menu. If they say yes, " +
                            "their invite appears under Invites.", SailwindUi.Small);
            if (GUILayout.Button("Withdraw", SailwindUi.Button, GUILayout.Width(Px(140f)))) CoopPresence.CancelAsk();
            GUILayout.EndVertical();
            GUILayout.Space(Px(10f));
        }

        private static void DrawFriendList()
        {
            var friends = CoopPresence.Friends;
            if (friends.Count == 0)
            {
                GUILayout.Label("None of your Steam friends are in Sailwind right now.", SailwindUi.Label);
                GUILayout.Label("This list only shows friends who are in the game at this moment. Steam has " +
                                "no way to tell us about anyone else.", SailwindUi.Small);
                return;
            }

            var lm = Plugin.LobbyManager;
            ulong ourLobby = (lm != null && lm.IsInLobby) ? lm.LobbyId.Value : 0UL;
            bool weHost = Plugin.IsHost;
            bool weAreSolo = !Plugin.IsMultiplayer;

            foreach (var f in friends)
            {
                if (f.IsAskingUs) continue;   // already shown, with its own actions, above

                GUILayout.BeginHorizontal();
                DrawAvatar(f.Id);

                GUILayout.BeginVertical();
                GUILayout.Label(f.Name, _name);
                GUILayout.Label(DescribeFriend(f, ourLobby), SailwindUi.Small);
                GUILayout.EndVertical();

                GUILayout.FlexibleSpace();
                GUILayout.BeginVertical();
                GUILayout.Space(Px(8f));
                DrawFriendAction(f, ourLobby, weHost, weAreSolo);
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
                GUILayout.Space(Px(4f));
            }
        }

        private static void DrawFriendAction(CoopPresence.FriendPresence f, ulong ourLobby, bool weHost, bool weAreSolo)
        {
            // Already sailing with us: nothing to offer.
            if (f.LobbyId != 0UL && f.LobbyId == ourLobby) { GUILayout.Label("Aboard", SailwindUi.Small); return; }

            if (weHost)
            {
                if (Plugin.LobbyManager.GetMemberCount() >= SteamLobbyManager.MaxPlayers)
                {
                    GUILayout.Label("Crew full", SailwindUi.Small);
                    return;
                }
                if (GUILayout.Button("Invite", SailwindUi.Button, GUILayout.Width(Px(140f))))
                {
                    if (Plugin.LobbyManager.InviteFriend(f.Id)) Plugin.Notify("Invited " + f.Name + " aboard.", 5f);
                    else Plugin.Notify("Steam would not deliver the invite to " + f.Name + ".", 6f);
                }
                return;
            }

            if (!weAreSolo) return;   // a guest cannot invite and should not be asking elsewhere mid-voyage

            if (f.LobbyId == 0UL) return;             // not in a session; there is nothing to ask to join
            if (!f.HasCoop) return;                   // no mod, no session

            if (CoopPresence.OutstandingAskLobby == f.LobbyId) { GUILayout.Label("Asked", SailwindUi.Small); return; }
            if (CrewIsFull(f.Crew)) { GUILayout.Label("Crew full", SailwindUi.Small); return; }

            if (GUILayout.Button("Ask to join", SailwindUi.Button, GUILayout.Width(Px(140f))))
                CoopPresence.AskToJoin(f.Id, f.LobbyId, f.Name);
        }

        private static string DescribeFriend(CoopPresence.FriendPresence f, ulong ourLobby)
        {
            if (!f.HasCoop) return "In Sailwind, without the co-op mod.";
            if (f.LobbyId == 0UL) return "In Sailwind, sailing alone.";
            if (f.LobbyId == ourLobby) return "In your crew.";
            string crew = string.IsNullOrEmpty(f.Crew) ? "" : " (" + f.Crew + ")";
            if (f.IsCaptain) return "Captain of a co-op voyage" + crew + ".";
            return "Sailing with " + (string.IsNullOrEmpty(f.CaptainName) ? "a co-op crew" : f.CaptainName) + crew + ".";
        }

        /// <summary>Read "3/8" back out of the presence string. A malformed or missing value is treated as
        /// room available: the host's own capacity check is the one that actually decides, and refusing to
        /// let someone ask on the strength of an unparsed string would be a worse failure than a request
        /// that gets politely turned down.</summary>
        private static bool CrewIsFull(string crew)
        {
            if (string.IsNullOrEmpty(crew)) return false;
            int slash = crew.IndexOf('/');
            if (slash <= 0 || slash >= crew.Length - 1) return false;
            int have, max;
            if (!int.TryParse(crew.Substring(0, slash), out have)) return false;
            if (!int.TryParse(crew.Substring(slash + 1), out max)) return false;
            return max > 0 && have >= max;
        }

        private static void DrawAvatar(SteamId id)
        {
            float size = Px(44f);
            var rect = GUILayoutUtility.GetRect(size, size, GUILayout.Width(size), GUILayout.Height(size));
            var tex = SteamAvatarCache.Get(id);
            if (tex != null) GUI.DrawTexture(rect, tex, ScaleMode.ScaleToFit, true);
            else GUI.Box(rect, GUIContent.none, _band);   // a quiet placeholder while Steam fetches it
            GUILayout.Space(Px(8f));
        }
    }
}
