# Changelog

## [0.23.0] - 2026-12-31

### Fixed

- **A peer-to-peer host's Ready counts whenever it is pressed in the lobby.** After its last guest had left, the host's
  phase fell to `Lobby`, and `SetReady` did nothing until another peer came; nor did it while a peer was connecting.
  Nothing was logged. The host now goes back to `Synchronized`, where it was before, and its Ready counts at once. **A
  game that watched for `Lobby` to notice that its last guest had left has to use `OnPlayerCountChanged`.** A `SetReady`
  the session ignores, before the room is made or after it is left, now logs a warning.
- **A player who is still connecting is no longer refused because the others got ready (peer-to-peer).** The match
  started during the handshake, and the player got `RoomFull`. The start now waits for the handshake, up to 10 seconds
  from when that player connected and never past 10 seconds after everyone in the room is ready, and not at all when the
  room is full. The player then has to get ready too, so `OnAllPlayersReadyChanged` can come well before the countdown,
  and come with false again before it. A player whose handshake is not over even then comes in as a late joiner (next
  entry).
- **A player who joins during the countdown comes in step with the others.** It got its state before the match had built
  its world. Peer-to-peer it desynced as the match began and had to resync, at times another guest with it, or its game
  threw in every tick for want of that world. From a server it played on an empty world for about a second, and the
  match began about a second late for everyone. Its join now completes once the match runs: the join call returns then,
  and the others get `OnPlayerJoined` and `OnPlayerCountChanged` then, so a lobby that reads `PlayerCount` counts it
  later. An app that is gone by then takes no place, and neither does one that is gone when a server's identity check of
  it ends. The wait does not use up its `connectTimeoutMs`, as long as that is well above 2 seconds and above the time
  the host's or server's `OnInitializeWorld` and `OnGameStart` take, and an identity validator is still asked before it.
  A player whose handshake or check is not over when the countdown begins comes in the same way, where it got
  `RoomFull`, though its validator may have been told `IsLateJoin` false; with `AllowLateJoin` off it gets
  `LateJoinDisabled`. This takes a host or server on this version. An app on an earlier version can join too, but gives
  up with `TimedOut` where the wait outlasts its `connectTimeoutMs`. The player is not in the world the match begins
  with: when others leave during the countdown, the match begins with those who are left, even if they are fewer than
  `MinPlayers` or only one, and on a server even with nobody. **A game that ends its match when one player is left has
  to wait until a second one has come in.** The Brawler sample now does: a match that a player began alone ended at
  once, won by that player or, with a bot that was there before that player's character, by the bot, and now goes on.
  Without bots, if nobody comes, it goes on until that player's stocks are gone, and then nobody wins, or until the time
  limit. Once two characters have come in, a bot's included, a match of the sample now also ends when only one player
  has stocks left while another has no character yet: one who left before getting it, one who is just coming in, or one
  whose app is still loading. The last two then find the match over. Build the sample's apps and its server together.
  With a new server, an app of an earlier build ends a match that one player began alone while the others play on, and
  plays on alone after one that ended without such a character. The server's `--verify` can report a recording of either
  from an earlier build as a claim mismatch. **A peer-to-peer guest whose own clock runs late now starts its match as
  the host's first state arrives:** its countdown can end a little early, and `OnGameStart` can come from inside the
  transport's poll. Upgrade the guests of a peer-to-peer game together with the host: a host lets the player in once its
  guests have started, or a second after its own start, but one on an earlier version can still desync once, when it
  starts later than that or the player's handshake ends just after the host's start.
- **`GetPlayerConfig` gives each player's own `PlayerConfig`.** It gave the last one received for every player, the
  local one included, on every peer-to-peer peer, server and client. An app on an earlier version still reads it so.
- **A player who comes into a running peer-to-peer match gets the `PlayerConfig`s sent before.** It had none of them:
  `GetPlayerConfig` gave null for the players who were there first. This takes a host on this version, whatever the
  guest's. From a server it had them already. They come as the host's `IPlayerConfigEntitlementGuard` left them, and the
  player's own guard sees them again, so a guard has to leave its own replacement unchanged. They are there from the
  start of its session: read them with `GetPlayerConfig`, no `OnPlayerConfigReceived` comes for them, and a later one of
  the same player comes with `firstTime` false. An app on this version, a server's client included, can already read
  them in the `OnFullStateApplied` of the state it comes in with. An app restarted to reconnect still gets none, and a
  player who joins in the lobby still does not get those sent before it joined, from a server either.
- **An app that hangs while it joins or reconnects no longer holds the match up (peer-to-peer).** Its player kept its
  place for as long as the link stayed open. On a host whose frames ran several ticks, some of the ticks it filled for
  that player stayed empty and no peer verified past them, until the match ended. The host now fills every tick. A
  player that has not finished its catch-up after 5 seconds and has sent nothing for as long counts as presumed dropped:
  its app can start again and get back in at once, unless it was joining and had not made its session yet, as the
  session stores the credentials. Otherwise it leaves `ReconnectTimeoutMs` later, and is told so (next entry). **An app
  that takes longer than that to load, a scene between the connection and the session for example, now loses its place:
  raise `ReconnectTimeoutMs` if yours can.** With `UsePrediction` off nothing changes: an app that hangs still holds the
  match up.
- **An app that has lost its place in the match is told so (peer-to-peer).** The host gives a player's place up when its
  app has stood still for too long, and gives it to another app that reconnects as that player. The app that had it got
  `OnPhaseChanged` with `Disconnected`, without a reason, and played on alone. Right after that it now gets
  `OnReconnectFailed`, with `TimedOut` or `AlreadyConnected`. **It can come without `OnReconnecting` before it: a game
  that does nothing in `OnReconnectFailed` has to leave the match there.** A game that stops its session at
  `Disconnected` already does not get it. The stored credentials are cleared with `TimedOut` and stay with
  `AlreadyConnected`, as the other app may have stored them. When the host's app quits, when the host cuts an app off
  for bad data, and once the match has ended, only `Disconnected` comes, as before. This takes a host and a guest on
  this version. Of two apps that ask to come back as one player at the same time, the one refused now gets
  `AlreadyConnected` too, where it got `InvalidPlayer`. A game that clears the stored credentials itself when
  `ReconnectAsync` fails should keep them with `AlreadyConnected`.
- **A session made on a link that is already lost notices it.** An app that stood still at the end of its join or its
  reconnect, until the link was gone, and made its session a frame or more after the connection was complete, made it
  all the same, stayed in `Playing` alone and was told nothing. The session now handles the loss in its first `Update`:
  it reconnects, or goes to `Disconnected`, and the driver stops one that was not in a match yet, also when the game has
  left the room from a callback. A game that joins with `JoinAsync`, `JoinP2PAsync` or `JoinServerDrivenAsync` was told
  already.
- **Many callbacks of the game no longer cost a player its place when they throw.** One in `OnPlayerCountChanged` or
  `OnAllPlayersReadyChanged` as a player came into a running match left that player out, though the host or server
  counted it. Both now come once the join is complete, right before `OnPlayerJoined`. One in `OnPlayerCountChanged`,
  `OnPlayerJoined` or `OnPlayerConfigReceived`, or in the `IPlayerConfigEntitlementGuard` or the
  `IPropagatedTicketVerifier`, could end the match of a peer-to-peer guest that was there first, and one in the host's
  `OnPlayerConfigReceived`, guard, verifier or `IPlayerIdentityValidator` everyone's. One in the verifier of the host or
  of the app that came in kept that app out. A server's validator can answer later, through the handle it returns: a
  throw in that handle stopped the whole room, with the match running in it, until the app whose ticket was being
  checked gave up, and one in its `Dispose` as the room closed stopped the whole server. One in `OnResyncCompleted` as a
  full state was applied cost a peer-to-peer guest its place, and one in `OnHashMismatch` or `OnDesyncDetected` left it
  playing on in another state than the host's. One in `OnReconnected` or `OnResyncFailed` could cost a peer-to-peer
  guest its place too. On a server's client that gives up its match, one in `OnResyncFailed` kept the match going,
  without `OnMatchAborted`. One in `OnCatchupComplete` kept `OnLateJoinActivated`, where a game gives its first
  commands, from ever coming. One in `Save` of the game's `IReconnectCredentialsStore`, or in its `IDeviceIdProvider` as
  the credentials are made, kept a player out of the match, as it started or as the player came into it. One in `Clear`
  stopped an app halfway as it left the room, its `Phase` still `Playing` and without `OnSessionStopped`, and kept
  `OnReconnectFailed` from coming where a reconnect was refused. **In these places a throw is now caught and logged as
  an error. So is one in `OnMatchReset`; one in `OnMatchEnded` or the replay's `OnRecordingStopped` as a full state is
  applied; one in `OnPlayerJoined` as a player comes into a running match; and one in a peer-to-peer guest's
  `OnGameStart` as the host's state starts its match.** `OnDesyncDetected` comes also when `OnHashMismatch` threw. A
  `PlayerConfig` at which a guard threw is dropped by that peer, and by a host for everyone: a peer without that config
  desyncs from the others if the simulation reads it. A player at whose ticket a guest's verifier threw keeps the name
  the host gave and has no entitlement there, as with a ticket that does not verify. Where the host's verifier threw,
  the host goes on with the entitlement its validator gave, or with none at its own ticket. Peers that hold different
  entitlements for the same player desync if the simulation reads them. Where a peer-to-peer host's validator throws at
  the ticket of a player who joins, or `IsComplete` or `Outcome` of a handle that a server waits for throws, that player
  is refused with `IdentityValidationFailed`. A throw of the validator at the host's own ticket still leaves `HostGame`.
  Only the log tells of a store that threw: after `Save` a restarted app may not get back into the match, after `Clear`
  it may go back to one the player has left. **Do not let a callback throw:** elsewhere a throw can still leave
  `Update`, and one that comes out of the transport's poll loses the messages behind it in that poll. One in a player's
  own app can still end the match for that player, and one on the host or server can end it for everyone: for example,
  as the match starts, in `OnInitializeWorld`, in `OnPhaseChanged` with `Playing`, in `OnAllPlayersReadyChanged` or in a
  server's `OnGameStart`; as a player leaves, loses its link or comes back, in `OnPlayerCountChanged`, `OnPlayerLeft`,
  `OnPlayerDisconnected`, `OnPlayerReconnected` or `OnReconnecting`; and while the match runs, in `OnSyncedEvent`, in
  `OnExtraDelayChanged` of a peer-to-peer app or in a server's `OnFrameVerified`. One in the `OnPlayerCountChanged` of
  the host or server as a player joins the lobby keeps that player out, and the match cannot start until that player's
  app gives up. One in a server's `OnPlayerJoinedWorld` leaves the player who comes in without what the game makes for
  it there. On a server's client one is caught in `OnReconnected`, `OnResyncFailed`, `OnCatchupComplete`,
  `OnPlayerConfigReceived` and the credentials store, in `OnPlayerCountChanged`, `OnAllPlayersReadyChanged` and
  `OnPlayerJoined` as another player comes into the running match, and in `OnHashMismatch`, `OnDesyncDetected`,
  `OnMatchEnded` and the replay's `OnRecordingStopped` as a full state is applied, but not in `OnResyncCompleted`.
- **A command the game gives while its app catches up or reconnects no longer makes it differ from the others
  (peer-to-peer).** Given with `InputCommand` or `IssueOnce` after a late join or a restart to reconnect, before the
  catch-up had ended, it could come for a tick the host had already filled for that player, and so could one given with
  `InputCommand` while the app awaited a full state or had lost its link. The app then differed from the others for a
  few ticks, or until it resynced, and at times the others resynced with it. `InputCommand` now drops such a command, a
  system command aside. `IssueOnce` holds a reliable one until the app goes on, and gives any other again at its next
  retry; after a resync that brings a state far behind the host the reliable one goes out about a round trip later than
  before. Commands from `OnPollInput` are not affected. **A command given once with `InputCommand` during the catch-up,
  while a full state is awaited, in `OnResyncCompleted` or `OnReconnected`, or in `OnMatchReset` when the reset came in
  place of a state the app had asked for, could run and now does not, and no log says so. Give it with `IssueOnce`, or,
  after a late join or a restart to reconnect, in `OnLateJoinActivated` itself.** That callback does not come after a
  resync or a reconnect within the session, and for about 0.2 seconds after it a command given once can be lost to those
  the game sends from `OnPollInput`, as before. This takes a guest on this version, whatever the host's.
- **`IReliableCommandHandle` tells what went out.** `IssueCount` counted, and the log told as `Retry`, commands that
  were never sent: ones dropped right after a peer-to-peer guest had caught up, resynced or reconnected, until the host
  had answered it, ones for a tick that already has one of that player's, ones a server's client gives while it
  reconnects, and on a peer-to-peer host every retry of an `IReliableCommand`. It now counts only what goes out or is
  held to go out: it can be 0 after `IssueOnce`, and on a peer-to-peer host it stays at 1 while an `IReliableCommand` is
  not confirmed; one of a server's client still counts as sent once. **A peer-to-peer game that gives up after a number
  of tries has to count them in the factory it gives `IssueOnce`, which is still called at every retry.**
  `OutstandingTargetTick` is -1 while nothing is out, and for a system command, which every `IReliableCommand` is: it
  takes no input's place, so `WouldCollideAt` is false for it. A peer-to-peer game that sends no input where
  `WouldCollideAt` is true left inputs out that it had no need to leave out. They now go out.
- **A guest that was held up while it reconnected within its session comes back in step (peer-to-peer).** When its app
  stood still for about 1.6 seconds or more at the defaults, or the host's state took several seconds to arrive on a
  slow link, it sent commands for ticks the others could no longer roll back to, and it, and at times the other guests,
  desynced. It now asks the host for a fresh state first, so `OnResyncCompleted` comes twice, and where states are slow
  to arrive it can wait longer than before. This takes a guest on this version, whatever the host's. Upgrade the guests
  together with the host: where the host's frames run several ticks, a guest on an earlier version that is held up that
  long now desyncs, and at times the others resync with it, instead of holding the match up. **If the fresh state takes
  longer than `ResyncMaxRetries` × 5 seconds to arrive, 15 at the default, the host resets every player to its own
  state, and does so again while the link stays that slow:** raise `ResyncMaxRetries` if your states are that large. The
  reconnect's state and the fresh one together have to arrive within about 5 seconds plus `ReconnectTimeoutMs`, or the
  player loses its place: raise that too if yours take longer. With `CorrectiveResetCooldownMs` above its default of 5
  seconds, such a match can end with `StateDivergence`.
- **Two players who come in at about the same time no longer make a Unity host throw (peer-to-peer).** When the catch-up
  of one ended while the other's went on, the host threw an `InvalidOperationException`, once, and lost the rest of that
  frame. The match went on. A Godot host was not affected.
- **A host with `UsePrediction` off no longer crashes when it has to wait for one guest's input while another is
  disconnected (peer-to-peer).** The fill of the lost player's ticks called itself without end, and the process ended
  with a stack overflow. An ordinary link loss in a match of three or more players was enough.

### Compatibility

- **Upgrade every app of a peer-to-peer match together, the host's and the guests'.** The message layouts are those of
  0.22.0 and the versions can still play together. Most fixes above need the guest, the host or both on this version,
  as their entries say, and a guest on an earlier version can desync where one on this version does not, for example
  when it starts late in a match someone joined during the countdown, or was held up for long while it reconnected. A
  host now puts a reason, 128 plus the `ReconnectRejectReason`, into the disconnect of an app that has lost its place;
  an app on an earlier version only goes to `Disconnected`, as before. A server on this version takes apps on an
  earlier one. **If your simulation reads `GetPlayerConfig`, do not mix versions, with a server either:** an earlier
  app reads the last config received there, for whichever player, and can desync. Build the Brawler sample's apps and
  its server together.
- **What a game may have to change.** All but the last are peer-to-peer, and each is told in its entry above.
  - It has to leave the match in `OnReconnectFailed` also when no `OnReconnecting` came before it.
  - After its last guest has left, a host's phase is `Synchronized`, not `Lobby`: watch `OnPlayerCountChanged` instead.
  - An `InputCommand` given while the app catches up, reconnects or awaits a full state is dropped, a system command
    aside: use `IssueOnce`, or `OnLateJoinActivated` after a late join or a restart to reconnect.
  - Where an app can take longer than 5 seconds plus `ReconnectTimeoutMs`, 65 at the defaults, to load as it comes into
    a running match, raise `ReconnectTimeoutMs`.
  - A rule that gives a command up after a number of tries has to count them in the factory given to `IssueOnce`, not
    with `IssueCount`.
  - An `IPlayerConfigEntitlementGuard` has to leave its own replacement unchanged: a late joiner's guard sees it again.
  - Where a full state can take longer than `ResyncMaxRetries` × 5 seconds to arrive, 15 at the default, raise
    `ResyncMaxRetries`.
  - A rule that ends the match when one player is left has to wait until a second one has come in.

### Tests

- **Apps that stop while they come in, and Ready in the lobby.** 145 more dotnet test cases, 88 in
  `P2PStandInLimitTests`, 30 in `P2PStandInLongFrameTests`, 26 in `P2PLobbyReadyTests` and one in
  `P2PDropWithoutPredictionTests`: 118 fail on the code before, and the other 27 check that what already works stays the
  same. Two tests that expected a host whose guest has left at `Lobby`, one in `HandshakeTests` and one in
  `ReconnectTests`, expect it at `Synchronized`. The one on the `CatchupComplete` of a guest that reconnected within its
  session too far behind the host is removed: such a guest asks for a fresh state instead.
- **Joins during the countdown, apps that have lost their place, commands given while an app comes in, and code of the
  game that throws.** 359 more dotnet test cases, 178 in `P2PStandInLimitTests`, 102 in `P2PCountdownJoinTests`, 63 in
  `SdCountdownJoinTests`, 7 in `SdReconnectTokenTests`, 6 in `PeerMessageLimitTests`, 2 in
  `ConnectionResultKeepsMessagesTests` and one in `RecoveryLadderUnitTests`: 285 fail on the code before, and the other
  74 check that what already works stays the same. In `P2PInputCommandExtraDelayTests` three cases that expected a
  command given during the catch-up to run on every peer expect it on none. In `P2PFullStateOwnReliableTests` three that
  expected a held command in the very frame its state is applied allow it a round trip later. In
  `P2PUnnoticedLinkLossTests` four expect `AlreadyConnected` where they expected `InvalidPlayer`, and the one in
  `PlayerCountAccountingTests` on a handshake that ends after the start turns late join off. One in
  `PeerMessageLimitTests` no longer expects a target tick for an `IReliableCommand`, and one in
  `ReliableCommandTrackerTests` expects -1 after a resync. Five in `P2PCatchupFirstOwnTickTests` and four in
  `P2PUnnoticedLinkLossTests`, on what the host does with a command of an app that comes in, send it as an older guest
  does: the guest now drops it. The Brawler server's `--test` has seven more checks, on a player who is alone and on the
  last one left.

## [0.22.0] - 2026-12-29

### Changed

- **A peer-to-peer host takes as many spectators as `SessionConfig.MaxSpectators` says, and none at its default of 0.**
  Only a server counted its spectators. A peer-to-peer host took any spectator its transport had a connection left for,
  and each one used up a player's: two spectators kept the guest of a two-player room out, and a guest that had lost
  its link could not come back once a spectator had its place. The host now refuses a spectator past the value, and
  `StartHostAndListen` opens the transport for `MaxPlayers + MaxSpectators` connections. **A game with peer-to-peer
  spectators has to set `MaxSpectators`**, and one that calls `Listen` itself has to pass the sum. The message layout is
  unchanged. The Brawler sample's Unity config now allows 4, as its server's does.

### Fixed

- **A spectator no longer holds every input of the match.** It kept the commands of every tick since it joined, where a
  player drops the ones it can no longer roll back to. With small commands, that was 13 to 27 MB more after 10 minutes
  with two to four players, and up to 600 bytes allocated a frame, as no command went back to its pool. It now drops
  them as a player does, peer-to-peer and server-driven.
- **A spectator finishes the full state it starts from as a player does.** One that joined a match already over was
  never told: `OnMatchEnded` was not raised, `IsMatchEnded` stayed false and the session stayed open. One that joined a
  match with buildings logged a static environment mismatch that was not there, and as that is logged once, a real one
  after it was not seen. And the game's `OnFullStateApplied` was not called. A spectator now gets `OnMatchEnded` once,
  and closes `ClientShutdownGraceMs` later as one that watched the end does; its navmesh is matched to the state's
  buildings before the check; and a state whose hash is not the host's is logged as an error. `OnFullStateApplied` is
  therefore called on spectators too, where there is no local player. A peer-to-peer spectator that joins right after a
  building was placed can still log the mismatch once.
- **`OnFrameVerified` is raised on a spectator.** It never was, and `ComponentMemoryPeakSampling` recorded nothing
  there. It is now raised once for each tick the spectator verifies, and again for a verified tick it runs again, as on
  a player.
- **A host alone in its lobby can get ready after a spectator has left (peer-to-peer).** Its phase fell to `Lobby`, and
  `SetReady` did nothing until another peer came. The same went for a connection that never joined. The host now goes
  back to `Synchronized`, where it was before.
- **A spectator session that fails before it starts closes its connection.** It told its caller and left the transport
  open, with its two threads. It now stops itself first, and the game can try again from the failure callback.
- **A spectator session that has ended lets go of its transport.** It stayed subscribed, so on a transport the game used
  again the old session answered first: asking for another room of a server went to the first room again, and one that
  had watched and then joined to play was taken for a spectator or refused with `RoomFull`, and never got in. The same
  went for one whose transport did not start. A transport made for each call, as `SpectateAsync(host, …)` does, was not
  affected.
- **A guest that asks to reconnect before the host has noticed its link is gone gets back in (peer-to-peer).** The host
  answered `InvalidPlayer`, and the guest gave up. The host now waits until it counts the old link as lost, in a second
  or two as a rule, and takes the request then. Guests that lose their links together are all taken, where the transport
  has a connection left for each. The host still refuses a request for a player whose commands go on arriving, as a
  second instance of the game with the same credentials makes, about a second later.
- **A Godot host fills the ticks a player left before it takes the player back (peer-to-peer).** The Godot driver runs
  the transport ahead of the session, and a request to reconnect that came with the news of the drop was then served
  before the host had filled the ticks lost with the link. The host's verified tick could then fall several ticks behind
  for a couple of seconds. The host now waits for the fill in either order.
- **Cancelling a join or a reconnect closes its connection.** The link stayed open, so a host or a server that had just
  let the player in kept it: one that never got ready in the lobby, or one that never moved in the match and was never
  timed out. A connection that times out, and leaving a session that is reconnecting, close theirs too. On Unity,
  `StartHostAndListen` now cancels a join or a reconnect that is still in flight before it takes the transport. On Godot
  it goes on until it times out, and the room stays open. A Godot game that disposes the `KlothoConnection` of a join
  itself no longer gets `TimedOut` for it later: the `Task` of that join does not end.
- **An app that joins a running match starts from the state meant for it.** A corrective reset the host sent out while
  the app was still joining, or reconnecting after a restart, was taken for that state, and the app ran on an older one
  until a resync.

### Added

- **A spectator is told why it was not let in.** `SpectateAsync`, and the failure callback of
  `KlothoSession.CreateSpectator`, now give a `JoinFailedException` as a join does, with `RoomFull` when the session has
  no spectator place left. It was a plain `Exception` that said only that the host had disconnected.

### Tests

- **Spectators' inputs, places and start.** 75 more dotnet test cases, 54 in `SpectatorSessionTests`, 20 in
  `SpectatorSeatTests` and one in `HandshakeTests`: 59 fail on the code before, and the other 16 check that what already
  works stays the same. The tests that use a peer-to-peer spectator now set `MaxSpectators`, the one that expected no
  limit expects it, and one that expected `OnFullStateApplied` not to be called on a spectator expects one call.
- **A transport used again after watching, and a link loss the host has not noticed.** 40 more dotnet test cases, 8 in
  `SpectatorTransportReuseTests` and 32 in `P2PUnnoticedLinkLossTests`: 30 fail on the code before, and the other 10
  check that what already works stays the same.
- **Requests to reconnect in both of the orders a host runs its transport in, and connections that end early.** 104 more
  dotnet test cases, 78 in `P2PUnnoticedLinkLossTests`, 9 in `P2PColdReconnectOwnSlotTests`, 3 in
  `SpectatorTransportReuseTests` and 14 in the new `CancelledConnectionTests`: 61 fail on the code before, and the other
  43 check that what already works stays the same.

## [0.21.0] - 2026-12-27

### Fixed

- **A guest runs what the host has where the host did not take its command (peer-to-peer).** A guest held up for a
  second or so sent commands for ticks the host had already filled in for it, or could no longer roll back to. The host
  dropped them and told no one, so the guest alone ran its own there and desynced until a resync. A guest that took a
  second full state could end on commands the host held others for, in the same way. The host now sends that guest the
  command it holds, and the guest rolls back to it, or asks for a full state at once when it no longer can. The message
  layout is unchanged; a guest on an earlier version ignores the answer and resyncs as before.
- **A reliable command that reaches the host late runs at a later tick on every peer (peer-to-peer).** One for a tick
  the host had filled in for its guest, or more than `MaxRollbackTicks` behind the host, was dropped: the guest ran it
  and no one else did, and after the resync it was lost or sent again. The host now moves it to the tick its own next
  one would go to and sends it to every guest, and the guest that issued it takes it back from the earlier tick. No tick
  already verified changes. A command can therefore run later than the tick it was issued for, by about as long as the
  guest was held up: a game should not rely on that tick. Late commands of different types run in the order the
  guest issued them: one that would run ahead of an earlier one at the same tick goes to the next tick, for up to half
  of `MaxRollbackTicks` ticks. A guest that sends more late commands than fit in `MaxRollbackTicks` ticks at the cap of
  a tick (`MaxReliableCommandsPerTick`) is disconnected.
- **A reliable command around a corrective reset runs once on every peer (peer-to-peer).** One that reached the host
  after the reset, for a tick before it, was stored at a tick no peer runs again and was lost on every peer, and so was
  one that came right before the failure report the host reset on. The host now moves the first to a later tick, and
  runs the second before it takes the state it sends. A guest on an earlier version does not take the moved command, and
  asks for a full state where before every peer had lost the command.
- **A guest that has run a tick wrong and can no longer correct it asks for a full state at once (peer-to-peer).** A
  guest that heard nothing for longer than the rollback window ran on its predictions, rolled back only as far as the
  window reaches when the commands came, and ran on wrong until three hash checks had failed. No desync is reported for
  it now.
- **The host no longer keeps a guest's catch-up open for an answer the guest skipped (peer-to-peer).** A guest whose
  resync request timed out can get two answers and skip the later one. The host went on sending it catch-up batches
  until it left or resynced again. The guest now ends that catch-up as it skips the answer, and goes on with its own
  commands.
- **A guest whose loop stops while it catches up makes the whole stop up (peer-to-peer).** It made up the lag it had
  read before the stop and stayed behind by the rest until it next measured its lag.
- **A spectator runs the commands that take the place of the host's empty ones (peer-to-peer).** The host fills in empty
  commands for a guest it does not hear, and the guest's real ones replace them when they arrive within the rollback
  window. A spectator kept the empty ones and ended in another state with nothing reported: over a real transport it
  did each time a guest's link was lost for 1.2 to 2 s. It now takes the real commands and runs again from the first
  tick they change, up to `MaxRollbackTicks` + 4 ticks in one frame, as the players do. A Synced event of those
  ticks that was already dispatched is reported through `OnSyncedEventDivergence`. A spectator session keeps the
  snapshots and events of four more ticks for this. The message layout is unchanged, and a host on an earlier version
  works with it.
- **A spectator that joins while the host fills in for a guest ends in the host's state (peer-to-peer).** The state it
  started from already held the empty commands, and it cannot go back before that state. The host now serves it the
  state at the first tick a late command can still change, or the state at the end of its verified ticks when there is
  none. A match with an idle player, or one that a player left, has such ticks all the time: a spectator that joins it
  runs up to about `MaxRollbackTicks` more ticks as it starts.
- **A spectator no longer stops for good after a rollback of the host's (peer-to-peer).** The host resent the ticks a
  rollback had changed only once its verified tick rose. When that took long it had dropped their inputs, and the
  spectator got no more ticks. The host now resends them as it rolls back.
- **A spectator of a match a player joins while it runs ends in the match's state.** A spectator session did not act on
  the join: the player got no participant slot and the game's `OnPlayerJoinedWorld` was not called, so the spectator
  ended in another state from the join on with nothing reported. It did, peer-to-peer and server-driven, whenever it was
  watching as the player joined or came right after. It now runs the join as the players do. `OnPlayerJoinedWorld` is
  therefore called on spectators too, where there is no local player: read the player's data with
  `GetPlayerEntitlement`, which answers there from what the join carries. Upgrade the spectators together with a
  peer-to-peer host: one on an earlier version that joins this host up to about `MaxRollbackTicks` ticks after a player
  did now starts from a state before that join, and ends in another state.
- **A spectator is not told old events again when several ticks reach it at once.** After its link had been held up for
  three ticks or so, a spectator ran the new ticks together with the predicted ones it ran again. Events a little more
  than `MaxRollbackTicks` ticks old were then dispatched again, a Synced one as a false `OnSyncedEventDivergence`; after
  a hold-up longer than that, a new tick's events could come twice; and `OnTickExecuted` was not raised for the new
  ticks, so views were not updated for them. The spectator's state was right throughout. It now runs the new ticks as it
  runs any verified tick, peer-to-peer and server-driven.
- **A corrective reset that reaches a guest late no longer leaves it standing still (peer-to-peer).** When the link of a
  guest was lost as the host reset the match, the guest could have verified ticks past the reset before it reached it.
  It then dropped the full state it had asked for, or no longer held the commands of the ticks after the reset: it ran
  on, but its verified ticks stopped there for good, and some guests desynced. It now takes the state it asked for, and
  asks for one when it lacks those commands. This takes a guest on this version, whatever the host's.
- **A guest far behind the host settles after one resync (peer-to-peer).** With a full state that took longer than about
  the rollback window to arrive, the guest ran its own commands at ticks the host had filled in for it, desynced and
  resynced again, over and over on a slow link. It now sends empty commands until its own reach the host in time. After
  such a state its inputs stay empty for about as long again as the state took to arrive, while the host's verified
  ticks go on.
- **A guest that runs ahead of the host no longer stands still for 5 s in a resync (peer-to-peer).** The host answered
  at once with a state the guest had already verified past. The guest skipped it, and ran no tick until it asked again.
  The host now answers when its verified ticks are past the guest's.
- **A full state that takes longer than 5 s to arrive is sent once (peer-to-peer).** The guest asked again after 5 s and
  the host sent another state behind the first, which a slow link then had to carry too. The host now waits for the
  first to arrive. A state that takes longer than 15 s is still given up.
- **The full state of a resync stays the host's when another guest's commands are late (peer-to-peer).** A host that
  waited for the asking guest and for another one served the state at its current tick. The other guest's commands then
  changed that state on the host alone, and the guest that had asked desynced again. The host now serves the state at
  the end of its verified ticks there.
- **Late inputs that come one by one are not reported as a desync (peer-to-peer).** Each changes a tick's state hash,
  and the two hashes were compared 16 ticks after they first differed, before the last input had come. They are now
  compared 16 ticks after the last hash that differs. A peer that did diverge can be reported up to about the rollback
  window later than before.
- **A player that joins while another guest's commands are late runs the commands the others run (peer-to-peer).** As
  the host sent the new player its state, it filled in empty commands of that player for ticks before its join and sent
  them to every other peer. The new player alone did not run them, and it could desync and resync right after it joined.
  A replay and a spectator held those commands as well. The host no longer fills in ticks before a player's join.
- **A guest that has run ahead of the host comes back while its player presses inputs (peer-to-peer).** After the host's
  loop stood still, or with a host whose clock is a little slow, the guest was ahead of it and stayed there for as long
  as the inputs went on, as the throttle waits for idle ones: the host's commands reached it late, and it rolled back
  every tick. The guest now runs its ticks 5 % slower while it reads itself 3 ticks or more ahead, until it is level
  with the host: about 7 s for a lead of 10 ticks at the defaults.
- **A guest on a link that loses packets stays closer to the host (peer-to-peer).** A lost packet holds up the commands
  that tell the guest the host's tick. The guest read the old tick as a lead of its own and did not catch up: over a
  real transport, 100 ms one way with 3 % loss, it was 3 ticks or more behind about 75 % of the time while its player
  pressed inputs, and nearly all of it while they were idle. It is now 15 to 20 % and about 40 % there, as the guest
  takes no reading from a tick it heard more than 4 ticks ago, reads past the commands held up, and is held back only
  for a lead all of its last 40 readings show. With another 0 to 40 ms of jitter it goes from about 90 % to 50 %, and
  from all of it to about 40 %. A guest that runs closer to the host has less to spare: commands held up for longer
  than the rollback window can cost it a resync where it was far enough behind before.
- **A peer can no longer hold up a match with one large message.** A host and a server took a message of any size and
  passed the command in it on to every other player: over a real transport one of 1 MB stopped the others for about a
  second peer-to-peer and for half a second server-driven. And a few hundred bytes from a peer that had not joined yet
  could make them hold tens of megabytes. They now disconnect a peer that sends a message past a limit (below), and
  `LiteNetLibTransport` makes no room for such a message.
- **A client whose inputs no longer fit in one packet goes on with the match (server-driven).** A client repeats all the
  inputs the server has not acknowledged in one unreliable message, and `LiteNetLibTransport` throws on one past about
  1 KB. Each exception took the rest of the frame with it: the client fell behind, and ticks ran without its input. At
  the defaults it happened with commands of 120 bytes at a round trip of 200 ms, and with ones of 49 bytes when the
  link was lost for half a second. A command over about 1 KB threw each time and never arrived. The client now repeats
  only what fits in 1,000 bytes, and sends an input past that once over the reliable channel, where it can still come
  too late on a long link that loses packets. It also stops repeating the inputs of ticks the server has already run.
  The message layout is unchanged, and a server on an earlier version works with it.
- **A server-driven client that comes back to a match is not turned away for its own inputs.** It went on repeating its
  inputs while it reconnected. When they reached the server before the reconnect request — the request's packet was
  lost, for one — the server took them for a stranger's and closed the connection, and the client had to connect again.
  It now sends no input until the reconnect is complete.
- **An input lost on its way to the server is sent again in time (server-driven).** The server answered each input with
  that input's tick, and the client stopped repeating every input up to it, one lost before it as well. Unless a repeat
  went out before that answer came, the tick ran without the player's input: over a real transport, with a round trip
  of 60 ms and `InputResendIntervalMs` at 150, about 4 ticks of 240 at 3 % loss, and 12 when the link was lost for
  0.3 s. The server now answers with the last tick it has every input up to, and no input is lost there. Only the
  server changes, and the message layout does not: a client on 0.20.0 gains as well, but one that sends commands over
  about 80 bytes on a long round trip runs into that version's 1 KB limit a little more often.
- **The server no longer refuses an input it has already run (server-driven).** A client that did not hear the server's
  answers repeated inputs the server had taken and run. The server refused them as late, with a warning for each, and
  the client added delay it did not need, which cost it 4 ticks of its input: over a real transport, when only the way
  from the server was lost for 0.6 s. The server now drops such a repeat without a word. `OnCommandRejected` is still
  raised for an input that comes late.
- **A player who leaves before the match does not act in it (server-driven).** The server kept the inputs of a player
  who left the lobby, and gave its id to the next one to join, whose character then ran them. One command a game issued
  while it waited in the lobby was enough, and a modified client could steer the next player for the first 8 seconds or
  so. The server now drops what it holds of a player who leaves before the match runs.

### Added

- **`MaxPeerMessageBytes`, the largest message a host or a server takes from a peer.** 16,384 bytes by default, on
  `KlothoNetworkService`, `ServerNetworkService`, `ServerDrivenClientService` and, for every room of a dedicated server,
  `RoomManagerConfig`. 0 or below is no limit.
- **`IInboundSizeLimitedTransport`, for a transport that can refuse a message by its size before it arrives whole.** It
  is optional, and `LiteNetLibTransport` implements it. With a transport that does not, the message is refused once it
  has arrived.

### Changed

- **A game whose players send commands or player configs larger than 16 KB has to raise `MaxPeerMessageBytes`.** Set the
  same value on every peer, in `KlothoSession.OnSessionCreated`, and in `RoomManagerConfig` on a dedicated server. A
  guest or client does not send a command or a player config past its own value: it logs an error, the command's tick
  runs without it on every peer, and `IssueOnce` returns a handle that is already resolved. One on an earlier version,
  or with a higher value than the host's, is disconnected for it. What the host or the server sends is not limited, and
  the message layout is unchanged.

### Tests

- **The commands the host does not take as they were sent.** 135 more dotnet test cases, 111 in
  `P2PRefusedGuestCommandTests` and 24 in `P2PShortLagFollowTests`: 118 fail on the code before, and the other 17 check
  that what already works stays the same. One more Unity test case checks that only the host rolls back as far as it can
  where a guest now asks for a full state.
- **Spectators of a match whose host fills in for a guest.** 91 more dotnet test cases, `P2PSpectatorStandInTests`: 57
  fail on the code before, and the other 34 check that what already works stays the same. One Unity test case that
  expected a spectator to keep the empty command now expects the real one.
- **Spectators of a match a player joins, and the events a spectator is told.** 68 more dotnet test cases, 19 in
  `SpectatorLateJoinTests` and 49 in `P2PSpectatorStandInTests`: 46 fail on the code before, and the other 22 check that
  what already works stays the same.
- **Resyncs that take more than one full state.** 442 more dotnet test cases, `P2PResyncRecoveryTests`: 246 fail on the
  code before, and the other 196 check that what already works stays the same. The cases that needed a guest to drop the
  host's answer, or a second state behind the first, now get there another way.
- **A guest's lead over the host, and its lag on a link that loses packets.** 460 more dotnet test cases,
  `P2PLeadOverHostTests`: 173 fail on the code before, and the other 287 check that what already works stays the same.
  Two cases that checked an estimate no guest uses any more are gone.
- **The largest message of a peer.** 77 more dotnet test cases, 52 in `PeerMessageLimitTests` and 25 in
  `LiteNetLibMessageLimitTests`: 32 fail with the limits taken out, and the others check the limits' edges and that
  what already works stays the same.
- **The inputs of a server-driven client that do not fit in one packet.** 29 more dotnet test cases,
  `ClientInputPacketSizeTests`: 24 fail on the code before, and the other 5 check that what already works stays the
  same.
- **What the server answers a client's input with, and what a player who leaves the lobby leaves behind.** 29 more
  dotnet test cases, `InputAckTests`: 24 fail on the code before. The other five check that taking an input allocates
  nothing, that a wide future window costs no memory, that a late input of the next player is refused, and that a
  command issued in the lobby runs when its player stays.

## [0.20.0] - 2026-12-26

### Fixed

- **A returning guest's own commands no longer land on ticks the host stood in for.** After a peer-to-peer late join, a
  reconnect or a resync, the guest guessed how far the host's stand-ins for it ran. Where the extra delay was short of
  the round trip — before the host's first push, or on a link past the cap — its own commands replaced stand-ins the
  peers had already verified: they rolled back below their verified tick, and some links desynced. The host now stops
  standing in for the guest when its `CatchupComplete` arrives and answers with the last tick it filled for it, and
  the guest sends empty commands until then and its own from the tick after. The Specification says so.
- **A guest between two answers to its resync no longer runs its own commands where the host filled its ticks.** A
  guest whose resync request timed out ran on the first answer until the later one came, over ticks the host had
  already confirmed for it, and desynced. It now sends empty commands until the host has told it the last of them. A
  guest further behind the host than `MaxRollbackTicks` + 10 ticks can still desync and resync again; one whose loop
  stopped for about 3 s before it applied its resync resyncs up to twice, as before, while one that stopped for about
  2 s needs one resync where it needed two or three.
- **A rise in the extra delay right after a reliable command no longer stops the session.** A peer-to-peer peer took
  the tick of a reliable command it sent for one whose slot it had filled, though a reliable command fills none. When
  one went out as a tick ended, as a retry does, and the extra delay rose before the next tick, the peer's next command
  went past that tick, no peer filled the slot, and every peer's verified tick stopped there. The peer now keeps the
  last slot it filled apart from the last command it sent, and fills the ticks between with empty commands.
- **A rise in the extra delay before a peer's first command no longer stops its verified tick.** The first command of a
  peer-to-peer peer whose extra delay rose between the start of the match and that command — raised by the game, or
  pushed by the host to a guest whose loop stopped for about 2 s as the match started — left the ticks it skipped with
  no command, and the verified tick stopped below them for good. The peer now fills them with empty commands.
- **A reliable command issued around a resync or a reconnect runs once on every peer (peer-to-peer).** The host leaves
  a guest's command that reaches it after it served the state out of that state, and the guest cleared its own copy as
  it applied it. A command issued while the guest waited, or just before or after, so ran on some peers only, at two
  ticks or not at all, and the session desynced; with several issued in a row some were lost for good. The guest now
  holds its reliable commands from when it asks for the state, or loses its link, until it goes on from it, and sends
  again those the host has not taken, under their first sequence numbers. A command can still be lost by a guest
  whose loop stopped for longer than `MaxRollbackTicks` + 10 ticks.
- **An app restarted to reconnect no longer loses its first reliable commands.** It numbered them from 0 again, and the
  other peers dropped them as ones they had already run. It now goes on from the host's newest number.
- **A peer-to-peer host no longer rolls back below a state it has just served.** A late command that waited for its
  rollback when a full-state request arrived changed the ticks under the state the guest had already been sent, and so
  did a guest's own command that reached the host after its state was served. The host now runs a rollback to before
  the end of its verified ticks before it serves the state, and drops a guest's command for a tick below that state
  until the guest has gone on from it.
- **A reliable command too old for the host to run is no longer relayed.** A host that got a guest's reliable command
  for a tick more than `MaxRollbackTicks` behind it could not run it, but passed it on, and the peers that still could
  ran it. It now drops it, and the guest sends it again on its next retry or after the next full state it takes.
- **A guest that reconnects after a long link loss goes on with the match (peer-to-peer).** While its link was down the
  guest kept timing out the full state it was waiting for, and gave it up after about 20 s at the defaults
  (`ResyncMaxRetries` 3). Back within `ReconnectTimeoutMs` (60 s) it dropped the state the reconnect brought, and its
  verified tick stopped for good. A time-out after the link was back, before that state arrived, asked for a second
  state, which could stop it too. The reconnect's own time limit now covers the wait.
- **A late joiner, or an app restarted to reconnect, no longer misses the events of the tick it starts at
  (peer-to-peer).** It took the tick of the state it got for verified before it had run it. When the host's first
  inputs after that state came late — a latency spike, or a hitch of the host's loop — the tick never verified: its
  Synced events did not come, and a match that ended on it raised no `OnMatchEnded` on that peer. If a late command of
  another peer rolled it back to a later tick first, a wrong prediction for the tick stayed and the session could
  desync. The tick now verifies when the host's inputs for it arrive, as every later one does.
- **A guest being caught up no longer reports a tick's events as if the tick's reliable commands had not run
  (peer-to-peer).** The host sends a late joiner, or a guest that reconnects, its confirmed inputs tick by tick. The
  guest verified a tick as soon as every player's input for it was in, before the reliable commands and the joins of
  the same tick, which come right after them. Its state was corrected, but the tick's Synced events had gone out
  without those commands, which only `OnSyncedEventDivergence` told, and a match that such a command kept going ended
  on that guest alone. 0.19.14 does this too. The guest now verifies a tick once it has all of it.
- **A reliable command no longer comes too late for its tick's events (peer-to-peer).** A peer verifies a tick once it
  has every player's input for it, and a reliable command issued after its sender's input for the tick reached the
  others behind that input. A peer that had already run the tick, with its prediction right, verified it before the
  command came. Its state was corrected, but the tick's Synced events had gone out without the command, which only
  `OnSyncedEventDivergence` told, and a match that such a command kept going ended on that peer alone. It took a delay
  that rose past the extra delay, or packet loss. An extra delay that fell let it happen to a command issued before
  the input too. A system command now goes to a tick after the last one its sender has sent input for, and a late
  joiner or a reconnecting guest gets those the host already holds right behind the full state.
- **A player who joins as the host's extra delay comes down gets a tick's events with its reliable commands
  (peer-to-peer).** The host's next input then falls on a tick it has already sent input for, and it sends that input
  again. A late joiner, or an app restarted to reconnect, had it before the catch-up that carries the tick's commands,
  and verified the tick without them. The commands now go to it first.
- **A late joiner no longer starts from a state that misses a reliable command.** A peer-to-peer host could verify a
  tick before a guest's reliable command for it came, in the same way, and serve that state to a player who joined
  just then. The host corrected its own, but the late joiner's stayed wrong until a desync and a resync.
- **A spectator no longer gets a tick's Synced events without its reliable commands (peer-to-peer).** The host sent it
  the tick as verified before the command came, and the events had gone out by the time the tick was sent again.
- **Another guest no longer verifies a late joiner's join tick before the join (peer-to-peer).** Where the host's own
  input already reached `LateJoinDelayTicks` ahead, it placed the join on a tick whose input it had sent, and a guest
  further away than that many ticks had run the tick by the time the join came. The join now goes after the host's
  last input.
- **A guest no longer takes a full state that comes from a link it has lost (peer-to-peer).** On a transport that still
  delivers messages after the disconnect, the answer to a resync request could arrive while the guest was reconnecting.
  The guest ran on from it, sent inputs the host dropped, and then skipped the state of the reconnect, and the verified
  tick of every peer could stop for good. It now waits for the reconnect's state. LiteNetLib, the bundled transport,
  did not deliver one in our tests.
- **A guest whose state takes more than 5 seconds to arrive now reconnects (peer-to-peer).** The host sends the state
  right behind its accept, and the guest gave it 5 seconds before it asked again. The host drops a repeated request, and
  the guest dropped the state that came after it, so a large state or a slow link — 500 KB at 1 Mbps — ended in
  `MaxRetries` about 20 seconds in, with the state received. The guest now waits until the state arrives, the link is
  lost or `ReconnectTimeoutMs` passes. A state that never comes is reported as `TimedOut` at that limit. A guest that
  takes that long to get a state can resync again and again after it is back, as one that took 2 to 5 seconds did.
- **A server-driven client reconnects when the server closes its link before the state arrives.** It waited for the
  state of the closed link until `ReconnectTimeoutMs` passed, and failed with `TimedOut`. It now connects and asks
  again. A peer-to-peer guest did so after 5 seconds, and now does at once.
- **A reconnect goes on when the host refuses the connection or closes the link.** A full host or server refuses the
  returning guest, or closes the link it asked on, for as long as it still counts the lost link. The second time a
  connection ended this way the session driver stopped the session without `OnReconnectFailed`, and a request whose
  link had closed was given up as `MaxRetries` about 20 seconds in. The guest now connects and asks again until
  `ReconnectTimeoutMs` passes, and `Phase` stays `Playing` meanwhile. A server that closes every one of these links, as
  one does for a room that is gone and that the game does not open again, is reported as `TimedOut` after 60 seconds
  rather than as `MaxRetries` after 20.
- **A failed reconnect is reported once.** Past `ReconnectTimeoutMs`, `OnReconnectFailed(TimedOut)` came in every
  update until the session stopped, also after another reason had been reported, and a rejection that came late was
  reported as well. A peer-to-peer guest whose transport did not start reported nothing; it now reports
  `TransportStartFailed`, as a server-driven client does.
- **A guest that leaves the room stops reconnecting to it.** `LeaveRoom` during a reconnect left it running, so a
  session updated after it connected to the room again, and a service used for another room asked to reconnect instead
  of to join.
- **A guest that leaves while it waits for a full state no longer stops the match (peer-to-peer).** Its engine went on
  waiting. A session that was still updated after `LeaveRoom` during a resync, on an open link, gave up about 15
  seconds later: `OnResyncFailed` came, the host took the guest for one that was back, and every peer's verified tick
  stopped. `LeaveRoom` now ends the wait.
- **A link that comes up after a reconnect has failed adds no player.** The last attempt could still connect after the
  failure, and the guest then asked to join, so the room gained a second player for the same person. It now sends
  nothing. A game that calls `JoinRoom` again joins as before, and its peer-to-peer guest pings the host again, which
  it no longer did after a failed reconnect.
- **A guest's session can be created some time after its connection completes.** What the host sent in between was lost:
  a peer-to-peer late joiner or an app restarted to reconnect stopped verifying or desynced, a server-driven client had
  to fetch a second full state, and a player joining a room before the match missed who joined or got ready meanwhile.
  The `ConnectionResult` now keeps those messages, and the session takes them in its first `Update`.
- **A guest a few ticks behind the host catches up (peer-to-peer).** A guest that joined a running match, or whose app
  restarted to reconnect, ended its catch-up about its link behind the host and stayed there: about 5 ticks on a link of
  100 ms one way, 11 on one of 250 ms. So did one whose loop stopped for a moment, whose clock ran slow, or that took a
  full state while the other guests' links were longer. Its inputs came later than its link asked for, and without
  enough extra delay the other peers rolled back for as long as it stayed behind. A guest now compares its tick with the
  host's, its own link added, and runs one tick more per tick interval until it is within about 2 ticks. It does so once
  it has measured its round trip to the host, a few seconds after it enters the match. The throttle slows a guest only
  when it is 3 ticks or more ahead of the host. A guest among four or more peers that reconnected within the session
  over a faster link still read its lag with the old link's round trip and ended several ticks ahead of the host for as
  long as its player kept pressing inputs; it now measures the new link. The wire format is unchanged. A lag of about 3
  ticks or less can stay, and on a link that loses packets often — about 3 % — a longer one. A host that falls behind
  its guests still stays behind.

### Changed

- **A guest's inputs are dropped for about one round trip after a late join, a reconnect or a resync
  (peer-to-peer).** Until the host's answer arrives, `InputCommand` returns a command to its pool without sending it;
  system commands and reliable commands go out as always. The wait ends after 2.5 seconds without an answer, not
  counting the time in which the guest awaits the answer to a resync request, and after 15 seconds in all.
- **`IViewCallbacks.OnLateJoinActivated` comes about one round trip later (peer-to-peer).** It comes once the late
  joiner's inputs are no longer dropped, so a command sent from it runs on every peer; a late joiner that loses its link
  before that gets it after it has reconnected. `OnCatchupComplete` still comes as the catch-up ends: a command sent
  from it is dropped unless it is a system command, so send a late joiner's first commands from `OnLateJoinActivated`.
- **A guest's `IssueOnce` waits while the guest awaits a full state (peer-to-peer).** From a resync request or a lost
  link until the guest goes on from the state, a reliable command neither runs nor goes out; it does so then, at the
  target tick of that moment. While a second answer to the resync may still come it waits on, up to 2.5 seconds. A
  command the guest had already run may run at a later tick than before the state.
- **`OnResyncFailed` no longer comes while a guest reconnects (peer-to-peer).** It came about 20 s into a link loss. A
  game that closed the session or showed a message on it gets `OnReconnecting` as the link is lost, and
  `OnReconnectFailed` if the guest does not get back.
- **`VerifiedFrame` is empty for a moment after a late join, or as an app restarted to reconnect starts
  (peer-to-peer).** It holds no frame until the host's inputs for the first tick arrive, as after a resync; before, it
  held the state the peer got. The default views of a peer-to-peer game read `PredictedFrame` and do not change. A
  game that reads `VerifiedFrame`, or binds views to it, has nothing there for that time.

### Compatibility

- **Wire behavior change — every peer must run the same build as the host.** `CatchupCompleteMessage` (96) now also
  goes from the host to the guest; its layout is unchanged. A guest of an earlier build ignores it and goes on as
  before, against a host that stops standing in for it sooner. A guest of this build with a host of an earlier build
  gets no answer: its inputs are dropped for 2.5 seconds after each late join, reconnect or resync, and it then goes on
  as before; `OnLateJoinActivated` comes after them.
- **Wire format change.** `FullStateResponseMessage` (32) carries a new last field, `NewestReliableSequence`. A peer of
  this build does not read the message of an earlier build, which lacks it: a late join, a reconnect or a resync from
  a host of an earlier build does not complete.
- **A system command issued after the frame's input runs one tick later (peer-to-peer).** That goes for `IssueOnce` with
  an `IReliableCommand`, and for a system command of the game's own that the host sends with `InputCommand`. Issued
  before the input it shares the input's tick, as before, unless the extra delay has just come down. A late joiner's
  join can come later than `LateJoinDelayTicks`, by as much as the host's own input reaches past it. The wire format is
  unchanged; a guest of an earlier build still sends its own reliable commands as before.

### Tests

- **The end of the host's stand-ins, and the ticks an extra delay skips.** 194 more dotnet test cases: 295 new ones, 101
  of which replace cases whose values no longer reached what they check. On 0.19.14, of the cases as they stand now 71
  fail, 271 need the new members and 26 miss their precondition; of the 271, the eight for a rise in the extra delay
  fail there too once the check for the new members is left out.
- **Reliable commands around a full state, and a long link loss.** 263 more dotnet test cases, 256 of them in
  `P2PFullStateOwnReliableTests`: 146 of the 256 fail on the code before this change.
- **The tick a late joiner starts at.** 44 more dotnet test cases, `P2PStateTickVerifiedTests`: 26 fail on the code
  before this change. The case that pinned the old verified tick now pins the new one.
- **The ticks verified as a guest is caught up.** 38 more dotnet test cases, `P2PCatchupVerifiedTickTests`: 31 fail on
  the code before this change.
- **A system command before its tick's input.** 168 more dotnet test cases, `P2PSystemCommandBeforeSlotTests`: 120 fail
  on the code before this change. 48 cases that pinned the old ticks, or counted on a command that now comes earlier,
  are rewritten.
- **The steps of a reconnect, and the messages before the session.** 180 more dotnet test cases,
  `P2PReconnectTransitionTests`, `P2PMessagesBeforeSessionTests`, `SdReconnectTransitionTests` and
  `ConnectionResultKeepsMessagesTests`: 127 fail on the code before this change and six need its new members. Eight
  older tests whose scene needs those messages lost now drop them in the test harness.
- **A guest a few ticks behind the host.** 571 more dotnet test cases, `P2PShortLagFollowTests`: 354 fail on the code
  before this change and one needs its new members. One older test, whose guest believed in a link longer than its own,
  now gives every guest that link, and one that counted a guest's round trip samples across a reconnect counts the ones
  taken since.

## [0.19.14] - 2026-12-24

### Fixed

- **A peer-to-peer `InputCommand(command, extraDelay)` no longer stops the session.** No peer filled the ticks the
  extra delay skipped, so every peer's verified tick stopped just below the command for good. A peer-to-peer engine
  now ignores `extraDelay` and places the command at its normal target tick; a server-driven client keeps it as a
  lead. The API notes, GameDevAPI and SynchronizationDesign say so. 44 new dotnet tests; on 0.19.13 the 41
  peer-to-peer ones fail. The reliable-cap test that piled commands behind an extra delay is removed.
- **A guest that names a far first own tick and goes silent no longer stops the session.** After a reconnect or a
  resync, a guest whose `CatchupComplete` named a tick past the ticks it sent commands for stopped every peer's
  verified tick for good: the host stopped standing in for it there, and the quorum-miss watchdog passed it by while
  its catch-up lasted. Once a guest's `CatchupComplete` names a tick past the join tick of its catch-up, the watchdog
  takes it as any other player. The Specification says so, with what still stops the session. Thirteen new dotnet
  tests; on 0.19.13 six fail and one needs the new field.
- **A rejoining guest's stand-ins stop at its own commands.** When the host held another player's command far ahead as
  it served a reconnect or a late join, it stood in for the guest up to that tick, over the guest's own commands, and
  the other peers rolled back below their verified tick or desynced. The host now stops standing in for a guest once a
  command of the guest's own reaches it after the guest's `CatchupComplete`, and the quorum-miss watchdog then takes
  the guest as any other player; a command the game sends while the guest catches up leaves the stand-ins on.
  Twenty-five new dotnet tests; on 0.19.13 twelve fail and six need the new field.
- **A command for a tick its sender already holds no longer splits the peers.** A peer-to-peer peer whose extra
  delay dropped, or that called `InputCommand` twice for one tick, sent a second command for a tick it held. Every
  peer that held the first dropped it, but a guest that missed the first while it reconnected or joined took the
  second and ran another command than every other peer. The peer now sends the command it holds in its place, and the
  host does not relay a guest's command for a tick where it holds another one of that guest. The Specification says
  so. Forty new dotnet tests; on 0.19.13 thirty-three fail and one needs the new method.
- **A guest held up before its resync completes no longer stops the session.** The host stops standing in for a
  guest at the join tick of its resync, and the quorum-miss watchdog passed it by while its catch-up lasted, so a
  guest whose loop stopped before its `CatchupComplete` reached the host stopped every peer's verified tick. The
  watchdog now takes it as any other player once a stall at the join tick with no `CatchupComplete` reaches the end
  of the rollback window; a guest whose first command reaches the host within the window is not taken. The
  Specification says so. Thirty-six new dotnet tests; nine fail before this fix (on 0.19.13 ten fail and one does not
  build).
- **A guest's command that reaches the host past its rollback window no longer splits the peers.** The host's rollback
  for a command taken `MaxRollbackTicks` or more behind its tick ran a tick later, past the window, and left the host
  on what it ran there, while the other guests took the relayed command and ran it. The host now neither stores nor
  relays such a command, and confirms a tick above its verified tick that it holds no command of that player at with
  the prediction it ran there; one at or below it, which the host has cleaned up, is not confirmed again. The command
  still counts as heard from the player. A rollback deferred to the end of a frame that runs several ticks, as after a
  stall, now runs before them when they would carry it past the window. The Specification says so. One hundred and
  seven new dotnet tests; before this fix seventy-one fail and five miss their precondition.
- **A resync served at the host's current tick holds the commands the host took in that frame.** Their rollback ran
  at the end of the frame, after the state went out, and the guest that took the state desynced. The host now runs
  that rollback before it serves the state, as it does for a reconnect. The Specification says so. Three new dotnet
  tests; before this fix all three fail.
- **A sync hash mismatch is held 16 ticks before it is reported, up from 8.** After a resync on links of different
  lengths, the hashes that put a mismatch right arrived after 8 ticks, and the peers reported desyncs that were not
  there. A real divergence is reported 8 ticks later than before. The Specification, DesyncDiagnostics and
  SynchronizationDesign say so. Sixteen new dotnet tests; before this fix ten fail. Seven tests that counted the 8-tick
  hold follow the constant.
- **A guest applies the late answer to a resync request that timed out.** A guest whose resync timed out asked again,
  applied the first answer and dropped the second, while the host had registered its catch-up from the second; the
  guest desynced and resynced once more. The guest now applies a later answer of the same resync too, and sends its
  `CatchupComplete` again. A later answer for a tick the guest has verified past is skipped, and one that arrives
  after the guest gave up is dropped. The Specification says so. Twenty-one new dotnet tests; before this fix nine fail
  and four miss their precondition.
- **The host no longer rolls back for a guest that alone diverged.** On a desync with one guest, the host ran a
  rung-1 rollback even when another peer had matched its hash at that tick or later. It now skips that rollback; the
  desync count and the escalation to a resync are as before. SynchronizationDesign says so. Eleven new dotnet tests;
  before this fix eight fail and one needs the new method. The test that expected the host's rollback now expects none,
  and four late-join tests keep the host from hearing the other guests' hashes so that it still rolls back.
- **A peer-to-peer network service reused after `LeaveRoom` measures and pushes the next room's extra delay anew.** It
  kept the last room's round trips, per-guest delays and last push: a guest of the next room under a player id of the
  last one started from that player's round trip, and one under a new peer id got no push below the last room's delay.
  `LeaveRoom` now clears them, and a guest's last reactive report. Three new dotnet tests; before this fix two fail.
- **A peer-to-peer peer that runs every tick on predictions drops old data.** A peer whose remote inputs all arrived
  after it ran their ticks, as on long links, never dropped old inputs, sync hashes or records of sent commands, and
  they grew for the whole match. Such a peer now drops them after each tick. Sync hashes, and mismatches held for a
  report, are kept down to 4 × `MaxRollbackTicks` below the cleanup tick, so that a peer compares and reports the
  hashes of a peer on a link longer than `MaxRollbackTicks` covers. The Specification says so. Nineteen new dotnet
  tests; before this fix ten fail. Two tests that read what the host held at the end of a run read it when a command
  arrived and when its tick was verified.
- **A server-driven client returns its own command to the pool when a verified batch replaces it.** The batch
  replaced the command the client had input for a tick, or the empty one filled in for it, and left it to GC, so
  each tick's input allocated a command. The client now returns it to the pool. Five new dotnet tests; before this fix
  four fail, and the fifth, which runs in Debug only, fails too. A prediction-pool test now advances the transport
  each frame, so its second client runs.
- **A command an overwrite displaces goes back to the pool.** The server's input collector kept the latest copy of
  a client's resent input and left the copy it replaced to GC, and did the same with an empty input it keeps out of
  a real input's slot; a peer-to-peer engine left to GC the unsealed empty command a late real command replaces. On
  links long enough that clients resend inputs before the server runs their tick, the server allocated commands
  each tick. Each displaced command now goes back to the pool. Seven new dotnet tests; before this fix four fail, two
  more that run in Debug only fail too, and one passes.
- **Comparing or logging a large command no longer overflows the stack.** A command's serialized size is the
  sender's choice, and the engine serialized two commands on the stack to compare them and to log a wrong
  prediction: a command of 300 KB overflowed the stack of a new thread and ended the process. Commands over 1,024
  bytes are now serialized into pooled buffers. Nine new dotnet tests; before this fix four overflow the stack and abort
  the test run.
- **A peer-to-peer guest's follow window stays open to its cap unless the guest runs ahead.** After a full state
  mid-match, the window that runs the guest one tick more per tick interval closed the first time it read the guest
  as less than a tick behind. A lag that came back after that, from a frame of several tick intervals or from a link
  that held the messages of several intervals and let them go together, was not followed, and the guest stayed
  behind the host, in some runs with every other peer rolling back to the end of the match. A round that reads the
  guest as not behind now runs nothing and clears the samples, and the window closes at its cap; one that reads it
  three ticks or more ahead closes the window, so time sync slows an idle guest as it does outside the window. The
  Specification says so, and that among three or more peers a guest on a slower link than the others runs part of it
  behind the host, with or without a full state; SynchronizationDesign says the exchanged advantage cancels the link
  between two peers only. Ninety new dotnet tests; before this fix twenty-seven fail in Release and twenty-four in
  Debug, and eight run in Release only.
- **A peer-to-peer host takes a guest's pong once, for a ping it sent, and holds a guest's falling report.** A
  guest's pong for a ping never sent, a second pong for one ping, or a pong that echoes a forged timestamp each
  moved the round trip the host measures and could push a new extra delay to every peer; a guest that swung its
  reported extra delay between two values could move the common delay with each report, and logged a line each
  time. The host now takes a pong only for one of the last eight pings it sent, not for one older than a ping that
  guest answered, and only echoing the random nonce that ping carried; it measures the round trip from when it sent
  the ping, lowers the value it uses for a guest's report only once 80 host ticks have passed since that value last
  changed, and logs a report only when that value changes. A guest that answers its pings late still lengthens its
  round trip. The Specification says so. Thirteen new dotnet tests; before this fix ten fail. The `LeaveRoom` test also
  checks that the new state is cleared, and a limit-warning test that forged pongs now feeds the host's smoother.
- **A peer-to-peer host no longer raises its own extra delay for its rollbacks.** The engine attaches the
  client-reactive policy before the room makes it the host, so a host that rolled back in bursts raised the delay its
  own commands carry, which it reports to no one and no push brings back, and the policy stayed subscribed after the
  engine stopped. The policy now raises nothing on a host and unsubscribes on detach whatever the engine is by then. The
  Specification says so, and a report message's description no longer names a send interval that does not exist. Eight
  new dotnet tests; before this fix seven fail. A leave test that counted on the host's raise now ages the ping and push
  clocks, and a corrective-reset test leaves out the ticks the guest itself ran on its empty command.
- **A common extra delay a push raised comes down again.** A guest reports back the extra delay the host pushed it, and
  the host kept each guest's report as a floor, so a delay raised for rollbacks, or for a round trip that later fell,
  stayed up on every peer for the rest of the match; a server-driven server held each client's delay up the same way.
  The value a host or a server uses for a client's report now steps down by `ReactiveStep` once no report has renewed it
  for `ReactiveDeEscalateStableTicks`, down to 0, and a client whose first raise comes within 400 ticks of a step down
  waits twice as long for its next one, up to eight times. A raise is a report above the delay last pushed to that
  client as well, so a client reporting back a push raises nothing. The Specification says so. Twenty new dotnet tests;
  before this fix all twenty fail. The `LeaveRoom` test also checks that the new state is cleared, and a cold-reconnect
  test that holds a raise to its end sets a long `ReactiveDeEscalateStableTicks`.
- **A server-driven server takes a client's pong once, for a ping it sent, and logs a report only when it changes.** A
  client's pong for a ping never sent, a second pong for one ping, or a pong that echoes a forged timestamp each moved
  the round trip the server measures and the extra delay it pushes that client, and the server logged every report it
  got. The server now takes pongs as a peer-to-peer host does: only for one of the last eight pings it sent, not for one
  older than a ping that client answered, and only echoing the random nonce that ping carried, with the round trip
  measured from when it sent the ping on its own clock. The Specification says so. Fourteen new dotnet tests; before
  this fix eleven fail.
- **A peer-to-peer guest among four or more peers follows the host after a stall or a full state.** Among three or more
  peers a guest's lag is read from the median of the others' readings, which hides a slow link: a guest on a longer link
  than the others read part of it as lead, and one held up with no full state stayed far behind while the others rolled
  back for it to the end of the match. A guest now pings the host and takes its pongs as the host does. Its one-way link
  to the host, half its round trip in ticks rounded down and one more, is added to the reading that opens the follow
  window when it is far behind, and with three or more other peers to its own channel in the window's estimate. Only the
  other peers whose ticks still reach it count, and with none of them the link alone opens no window. A guest
  reconnecting within the session pings again only once the reconnect is done. The Specification says so. Thirty-six new
  dotnet tests; before this fix, with their round-trip precondition left out, eighteen fail in Release and sixteen in
  Debug, and eleven need the new members.

### Added

- **A peer-to-peer host warns when the extra delay it pushes stops covering a guest's round trip.** When a guest's
  smoothed round trip passes `RttSanityMaxMs`, which clamps it, or its delay is cut to half of `MaxRollbackTicks`, the
  host logs one warning for that guest, and an information line once the guest is back under nine tenths of both. It
  warns of a connected guest three times at most, the third warning saying so, and logs nothing more for it until it
  reconnects. A resync on such a link can leave the peers on different states. The Specification says so, says what a
  guest runs between two answers to its resync, and no longer says a round trip past `RttSanityMaxMs` falls back to
  `LateJoinDelaySafety`. Thirty-nine new dotnet tests; before this change five fail and two miss their precondition.

### Tests

- **A peer that takes a full state while behind rolls back no further than its tick.** Eight new dotnet tests; on
  0.19.13 six fail. The test simulation's full state carries no tick, and the snapshot the engine saves right after
  a restore stayed under the tick the peer stood at, so a peer behind the others could roll back below the state it
  took and its verified ticks stopped there. Aligning the test simulation now moves that snapshot to the restored
  tick. A guest behind the others that takes a corrective reset or a resync, with a peer stalled or a link dropped,
  rolls back no further than that tick, its verified ticks run on, and every peer ends on one state.

### Docs

- **`ISimulation` says which tick a restored simulation stands at.** After `RestoreFromFullState`, `CurrentTick` is
  the tick the full state was taken at; the engine saves a snapshot right after the restore, keyed by that tick.

## [0.19.13] - 2026-12-20

### Fixed

- **The quorum-miss watchdog confirms the commands the host ran.** When a P2P guest's commands reached the host past
  its rollback window and the guest then left, the watchdog filled the ticks below with a prediction made anew, which
  repeated the late command, while the host had run those ticks on the earlier prediction. The verified commands, and
  a replay recorded from them, then differed from the match the host ran. The host now fills the ticks it has run
  with the predictions it ran them with.

### Tests

- **The watchdog's fill after a late command.** 20 new dotnet tests; on 0.19.12 ten fail. A guest that leaves right
  after a stall on a link with no extra delay is verified with the commands the host ran, the same on every peer,
  and every peer ends on one state.
- **The fill after a dropped link.** Eight new dotnet tests; none fail on 0.19.12. When a guest's link drops after it
  leaves, the ticks from its last command are verified with the commands the host had run when it learned of the
  drop, the same on every peer.

## [0.19.12] - 2026-12-20

### Fixed

- **A guest served a resync past the commands it sent no longer diverges.** A P2P host far behind on its verified
  ticks serves its current tick, which holds the host's predictions of the guest for ticks the guest never sent.
  The guest then sent empty commands there and the peers' states split. The host now confirms those ticks with the
  commands it ran, sealed on every peer, and the full state's newest held tick is the tick before it.

### Tests

- **A guest served a resync past the commands it sent.** 24 new dotnet tests, replacing one; on 0.19.11 twenty
  fail and one does not build. A guest held up past the rollback window recovers with continuous inputs at link 1
  and with extra delays that differ between the peers; a guest held up before the answer to its resync resyncs at
  most twice; the ticks below such a full state are sealed, also those the host stood in for, and it carries its
  tick - 1; a late joiner's ticks before its join tick are not filled.

## [0.19.11] - 2026-12-20

### Fixed

- **A peer-to-peer guest held up past the rollback window recovers.** A guest whose loop stood still longer than the
  window, before a resync or reconnect full state or with no full state, sent commands the others could no longer
  roll back to. The host dropped its resync request inside the response cooldown, so the guest stood at its retry
  timeout, and the guest came back behind by the time it lost and never made it up while the others pressed inputs,
  so desyncs and resyncs went on. The host now answers a request held through the cooldown when it ends, and drops
  it with the guest or when a corrective reset goes out; a guest far behind the ticks the others send at follows
  them as after a full state. The desyncs end soon after the guest is back and every peer ends on one state.

### Tests

- **A guest held up past the rollback window.** 347 new dotnet tests; on 0.19.10 sixty-six fail. Past the window
  the peers recover — the last desync soon after the return, no long wait at a request, the lag made up, one state,
  the watchdog released, the guest's commands verified; within it nothing desyncs; a request inside the cooldown is
  answered when it ends, and not after the guest leaves or a corrective reset; with extra delays that differ between
  the peers no guest's follow window opens over and over.

## [0.19.10] - 2026-12-19

### Fixed

- **A peer-to-peer host no longer confirms a dropped player's slots with commands no peer ran.** With the quorum-miss
  watchdog off, a player that leaves for good is dropped only when the transport times out. Until then every peer
  ran the player's slots on its prediction — its last continuous command, then the empty command — but the host
  filled them with empty commands. Past the rollback window the peers could not roll back: they reported desyncs
  and asked for full states, or, past every window, held a state the verified commands do not give, so a replay
  of them diverged. The host now fills the slots below the tick it learned of the drop with that prediction, and
  tells the guests of the drop after that fill, so a guest never runs those slots on the empty command.

### Tests

- **A dropped player's fill with the watchdog off.** Eighty-eight new dotnet tests; on 0.19.9 fifty-eight fail. A
  drop heard after the leave takes no peer back past its rollback window, every peer verifies the commands it ran
  and those run again give its state, the fill is the prediction, with the watchdog on nothing changes, and a guest
  told of the drop already holds the fill below it, so a rollback it takes then runs no slot below the drop empty.

## [0.19.9] - 2026-12-19

### Fixed

- **A peer-to-peer host no longer serves an in-session resync or a late join a state holding its predictions.** The
  host serialized its current tick, which can run past its verified ticks on predicted inputs, above all of the
  requester, whose commands reach it a link late. Once the real commands came, the host rolled back below the
  served tick and the requester, holding no snapshots there, could not: their states diverged, and a second resync
  followed. The host now serves the state at the end of its verified ticks when its simulation still holds it and
  it lies within half the rollback window, and the requester's catch-up starts there, the commands the host holds
  from that tick with it. A reconnect and a spectator's request take the same state.

### Added

- **`IFullStateHistory`**, an optional interface for an `ISimulation` that can serialize the full state of a tick
  it holds a rollback snapshot of. `EcsSimulation` implements it. A simulation that does not is served at the
  host's current tick, as before.

### Tests

- **A resync's and a late join's served state.** Twenty new dotnet tests; on 0.19.8 fifteen fail and two need the
  new interface. A resync and a late join on a link the host's verified tick lags behind leave no desync and are
  served at the end of the host's verified ticks, past every tick the requester verified, and a resync's requester
  gets the held commands from that tick on; `EcsSimulation` serves a past tick with its hash and keeps its live
  state. Tests that rely on a state served at the current tick serve it so, and the resync marker tests set the
  test simulation's tick after a state replaces it.

## [0.19.8] - 2026-12-18

### Fixed

- **A late joiner that leaves before its join tick no longer stalls a session without prediction.** Every peer
  added the late joiner to the players it required at its join tick even after it had left, so with
  `UsePrediction` off the session waited there for a command that never came. A peer-to-peer peer now leaves out a
  late joiner the session no longer lists, as the join notification and a rollback already did.
- **An in-session resync's `CatchupComplete` goes with the full state the guest applies.** A guest awaiting its
  resync sent the marker on any full state it received, including one its retreat guard skipped, so the host took
  the tick of a state the guest had not applied as its first own tick, and no marker followed the state it did
  apply. The guest now keeps waiting after a skipped state and sends the marker once the awaited state is applied,
  or when it gives the resync up, so the host's catch-up for it, which keeps its watchdog off that player, ends.
- **A late joiner's verified chain no longer stops at its own commands below its command floor.** Until its join
  command reached the input buffer, the chain required the late joiner's own commands at ticks before its join,
  which the engine never takes, while the roster, the advance gate and prediction already left them out. The chain
  now judges join ticks as they do, and so does the Debug chain-break log.
- **`Stop` clears the rest of the session's state.** An engine reused for another session kept its last sent tick,
  its late-join command floor and prefill end, the follow window, the catch-up match, a resync in flight and the
  late system-command floor of the session before: the next session's first commands could be clamped above that
  tick or floor, its bootstrap state taken as a resync, and its late system commands below the old floor skipped.
  `Stop` now returns them to a new engine's values.

### Tests

- **Session edges.** Eighteen new dotnet tests; on 0.19.7 nine fail. A late joiner that leaves before its join
  tick does not stall a session without prediction, and one that stays is in the roster at its join tick; a skipped
  resync state keeps the guest waiting and the marker carries the tick of the state it applies; a guest that gives
  its resync up ends the host's catch-up with or without a corrective reset; the verified chain passes the ticks
  below a late joiner's own command floor; `Stop` clears the session's state.

## [0.19.7] - 2026-12-15

### Fixed

- **The Static Collider Viewer no longer logs an error on C# builds in the Godot editor.** When it had not been opened
  since the previous build, a build logged `ObjectDisposedException … 'Godot.LineEdit'`: closing the tool before a
  reload freed its dock but kept references to the controls in it, and the next reload tried to save them. The tools
  kept working. Introduced in 0.19.6.

### Tooling

- **`Tools/check-godot-editor-reload.sh`** has a new scenario, `idle`: C# builds in a row without opening the tools in
  between.

## [0.19.6] - 2026-12-14

### Fixed

- **Converting a DataAsset JSON in the Godot editor no longer breaks C# reloading.** After one use of *Klotho: Convert
  DataAsset JSON -> bytes*, the next C# build ended in `.NET: Failed to unload assemblies`, and the editor had to be
  restarted. Json.NET looked up a string converter for each project type, and .NET's type descriptor cache then kept
  those types, and so the project's assemblies, alive. The DataAsset JSON reader now skips that lookup for types the
  editor can unload. Games, dedicated servers and Unity read as before.
- **The Godot editor plugin no longer logs an error every frame after a failed C# reload.** It calls its C# tools only
  while their scripts can run, and they work again once a later build reloads. Reported by @Muteless in #25.
- **The Godot editor tools work after a C# build.** A reload left the NavMesh Visualizer and the Static Collider Viewer
  without their state: their menus and buttons threw, and their docks and overlays could stay until the editor was
  restarted. They now close before the reload, and the menu opens them again. The FileSystem menu's JSON conversion,
  which did nothing after a failed reload and a later successful one, works there too.
- **The NavMesh Visualizer and the Static Collider Viewer open again after being closed on Godot 4.6.** That version
  frees a plugin's control along with the dock it removes; the tools now take theirs back first.

### Tests

- **DataAsset JSON leaves a collectible load context free to unload.** Eight new dotnet tests; without the change the
  three that read JSON and unload fail. The other checks pin that such a context picks the same JSON contracts and
  gives the same output as the default one.

### Tooling

- **`Tools/check-godot-editor-reload.sh`** drives the Godot editor tools in a headless editor through closing and
  reopening, C# builds, and a failed unload, and checks the docks, the overlays and the log after each step.

## [0.19.5] - 2026-12-12

### Fixed

- **A peer-to-peer rollback no longer drops the predictions below the tick it rolls back to.** A rollback cleared
  every prediction a peer held and predicted again only the ticks it ran again. The state below the rollback tick
  stayed as those predictions had made it, but when another player's real command for such a tick arrived later there
  was no prediction left to compare it with: no rollback followed, and the peer verified the tick it had run on the
  prediction. This happened whenever two remote players' commands reached a peer late by different amounts — a host
  that stalls while a late joiner connects, or guests on links that the extra delay does not cover — as the shallower
  rollback dropped the deeper player's predictions. The sync check reported a desync, which a rollback below the
  verified tick or a full state resync repaired, and at worst the peers ended in different states. A rollback now
  keeps the predictions between the verified tick and the rollback tick, so a late command is compared with the
  prediction that ran there and rolls the peer back when they differ; it still drops the predictions of the ticks
  it runs again and those at or below the verified tick. `IKlothoEngine.PredictionAccuracy` now counts a kept
  prediction when its real command arrives.
- **Predicted commands go back to the command pool.** The engine fills a player's missing input with a predicted
  command taken from `CommandPool` and never handed it back: once the pool ran dry, every prediction allocated a new
  command, and in Debug builds and the Unity editor the pool's ownership check held each one until the session ended.
  A peer-to-peer peer now returns a prediction when it leaves the pending list — compared with the real command,
  dropped by a rollback, or cleared by a full state, a late join or a spectator reset — and a server-driven client
  and a spectator return theirs after the tick that ran them. The per-tick command sorts no longer allocate. A system
  that keeps a command after `ICommandSystem.OnCommand` returns now reads another tick's values; copy what it needs.
- **Sent commands go back to the command pool.** The peer-to-peer network service never returned a command it sent —
  the game's command passed to `InputCommand`, an empty command filling ticks that a rise of the extra delay skipped,
  or the host's `PlayerJoinCommand` for a late joiner — and the engine never returned a confirmed command it dropped
  because it already held one for that tick and player. Both were left to the garbage collector, and in Debug builds
  and the Unity editor the pool's ownership check held each one until the session ended. The service now returns a
  command to `CommandPool` once it has serialized it and processed its own copy, and the engine returns a dropped
  duplicate. A command made with `new` and passed to `InputCommand` now meets the ownership check in those builds: it
  stays out of the pool, and a logger set with `CommandPool.SetDiagnosticLogger` reports it.

### Tests

- **A rollback keeps the predictions below the tick it rolls back to.** One hundred twenty-six new dotnet tests; on
  0.19.4 forty-six fail. With a host that stalls while a late joiner connects and with guests on links of different
  lengths, no peer reports a desync, rolls back below the tick it verified or requests a full state, and the peers end
  in the same state. Over 3,000-frame matches in which a guest stays, leaves or stops its loop, no peer reports a
  desync, and the prediction list never holds a tick and player twice or a prediction at or below the verified tick.
  A rollback keeps exactly the predictions between the verified tick and its own, and allocates the same with more
  of them kept.
- **Predicted commands go back to the command pool.** Thirteen new dotnet tests; without the change the nine that
  run fail. Over 4,000-frame peer-to-peer, server-driven and spectator matches, a few command instances serve every
  prediction and none goes back to the pool twice. A full state, a late join and a spectator reset hand back the
  predictions they clear. The per-tick sorts make no comparison delegate, allocate nothing and keep the order
  `List.Sort` gives.
- **Sent commands go back to the command pool.** Ten new dotnet tests; without the change seven fail. Over 4,000-frame
  peer-to-peer matches the pool hands the commands the game sends back to it, so the game sees at most one instance
  for every ten sends. The empty commands that fill skipped ticks, the host's `PlayerJoinCommand` and a duplicate
  dropped on arrival or in a catch-up go back to the pool. The empty command the network service reuses for its own
  fills never reaches the pool or an input buffer, and no command goes back twice.

### Tooling

- **`Tools/PhysicsDeterminismProbe` builds again.** It compiles the package's deterministic math, geometry and
  physics sources for .NET 8 and for .NET Framework 4.7.2, so the same code runs under CoreCLR and under the Mono
  runtime that Unity ships, and the two outputs are compared bit for bit. Since `FPHash` gained its `FixedString32`
  and `FixedString64` overloads the probe had not compiled; it now links the file that defines them, and CI builds
  it. Re-run against the Mono of Unity 6000.0, 6000.3 and 6000.6: every line is identical to CoreCLR.

## [0.19.4] - 2026-12-11

### Tooling

- **`Tools/RtsNavBench`, a headless benchmark for navigation crowds.** Two crowds swap sides of a wall through
  three narrow passages; for each unit count it reports `FPNavAgentSystem.Update` tick times (first tick, mean,
  p50, p95, max) and writes state-hash checkpoints with nothing machine-specific in them, so two machines compare
  with a plain diff, and `--determinism` checks two in-process and two child-process runs against each other.
  Use it to check a change to navigation for speed and for bit-identical results. CI now builds it, together
  with `Tools/DeterminismVerification`, so an API change cannot break either without notice.
  Contributed by @Skaiol in [#23](https://github.com/xpTURN/Klotho/pull/23).

## [0.19.3] - 2026-12-11

### Fixed

- **`FP64`, and every vector, matrix and shape built on it, no longer prints a decimal comma on machines whose
  culture uses one.** `FP64.ToString()` formatted with the current culture, so on a de-DE or ru-RU machine it
  printed `0,5000`, and the `ToString` of vectors, quaternions, matrices, shapes and contacts, which are built from
  it, read `(1,0000, 0,0000, -3,0000)`. `FP64.ToString()` and `FP64.ToString(string format)` now format with the
  invariant culture. To format with another culture, pass it to the new overload
  `FP64.ToString(string format, IFormatProvider provider)`, for example `ToString("F2", CultureInfo.CurrentCulture)`;
  a `null` provider means the invariant culture. Display only: no state hash, serialization or replay goes through
  these strings. Two tests that failed on such machines out of the box now pass.
  Contributed by @Skaiol in [#24](https://github.com/xpTURN/Klotho/pull/24).

## [0.19.2] - 2026-12-10

### Changed

- **Navigation's two all-pairs scans now take their candidates from an agent grid, with bit-identical results.**
  ORCA neighbour selection (every agent against every agent) and the position-correction pass (all pairs,
  `CollisionResolveIterations` times a tick) grew with the square of the agent count. A flat grid over the agents'
  positions now narrows both to nearby agents, and every pair still goes through the same test, in the same order
  where order matters, so positions, velocities and state hashes are unchanged and existing replays still verify. In
  an open-field crowd swap with the correction pass covering every agent, a tick of 1000 agents went from 83 to 23 ms.
  Agents spread 2^15 m (~33 km) or more apart on an axis keep the all-pairs path.
  `DebugCollisionGridPassCount` / `DebugCollisionAllPairsPassCount` and `FPNavAvoidance.DebugLastNeighborPathWasGrid`
  report which path ran.
- **The position-correction pass logs one warning the first time it drops agents past `FPNavTuning.MaxAgents`.** The
  cap, its default (64) and `DebugCollisionResolveTruncatedCount` are unchanged; with the grid, setting `MaxAgents` to
  the most agents one `Update` carries is affordable.
  Contributed by @Skaiol in [#22](https://github.com/xpTURN/Klotho/pull/22).

## [0.19.1] - 2026-12-10

### Fixed

- **A peer-to-peer player that leaves for good while behind no longer takes the other peers past their rollback
  window.** Since 0.19.0 the quorum-miss watchdog presumes a player dropped only once none of its commands has reached
  the host for its silence gate (45 ticks with the default settings). For a player whose commands trailed the host's
  tick by about 4 ticks or more as it left — as after its loop stalls — the ticks it stalls at then lay past the other
  peers' rollback window. The host filled them with empty commands, while every other peer, which the watchdog does
  not tell, had run them on its prediction of the player: they rolled back only part of the way and desynced, and
  each came back through a resync or two; the host clamped its own rollback there too. The host now fills those ticks
  with that prediction — the player's newest continuous command with its one-shot part cleared
  (`CommandBase.ClearOneShotForPrediction`), up to `MaxRollbackTicks` + 1 ticks past it, and empty commands beyond —
  so no peer rolls back for the fill, inside its window or past it, a peer that resynced between the leave and the
  watchdog included. The verified record now holds the player's last continuous input over those ticks, as every peer
  ran it, where it held empty commands — up to 51 ticks with the default settings — and so does a replay; a
  continuous command that carries one-shot intent without clearing it in `ClearOneShotForPrediction` repeats that
  intent there as well. This is the gap 0.19.0 left open under "Not yet covered".
  - Not yet covered: a peer that resyncs right after the player leaves, with its full state more than
    `MaxRollbackTicks` ticks before the watchdog presumes the drop, holds none of the player's commands from before
    that state and predicts the player empty there; it still rolls back only part of the way, desyncs and comes back
    through a resync.
- **A peer-to-peer guest that rejoins no longer waits on another player's command far ahead.** As a late joiner or an
  app restarted to reconnect ends its catch-up, it prefills its own slots up to the newest tick at which it holds
  another player's command, plus a margin, so that its first command lands past the host's stand-ins for it. Nothing
  bounded that estimate: one command of another player's far ahead of the current tick — the host relays commands
  well past its rollback window ahead — moved the prefill out to that tick, and the guest's own inputs ran that many
  ticks late. A guest that reconnects within the session skipped its prefill for such a command instead; its first
  command then met the host's stand-ins and rolled the other peers back below the tick they had verified, at times
  into a desync. On all three paths the estimate now counts, for each other player, the newest tick it holds a command
  at up to `MaxRollbackTicks` + 10 ticks past the current tick, less the margin. A command within that bound still
  moves the prefill as before, and a reconnect within the session whose estimate lay past it now prefills up to the
  bound where it skipped.

### Tests

- **A player that leaves for good behind the host.** Two hundred twenty-nine new dotnet tests; on 0.19.0 one hundred
  seventy-two fail. Across 96 runs of peer count, link latency, extra delay, the length of the player's stall and the
  other guests' link latency, a guest that leaves for good after its loop stalls leaves no live peer with a desync, a
  clamped rollback or a full state request, and the live peers end in the same state; so does another guest's resync
  20 frames after the leave. At each tick the host fills, every live peer verifies the player's last command up to
  `MaxRollbackTicks` + 1 ticks past it — with a one-shot part cleared — and the empty command beyond. Controls keep
  their results: commands that are not continuous are filled empty, and a guest that stalls for 40 frames and resumes
  ends in the same state on every peer. The predicted fill allocates nothing once the command pool holds its
  commands.
- **A rejoining guest and another player's command far ahead.** Fifty-two new dotnet tests; on 0.19.0 thirty fail. A
  late joiner and an app restarted to reconnect that hold another player's command past the bound at the end of their
  catch-up take their own inputs as soon as with no such command, and no peer rolls back below a verified tick or
  desyncs. A guest held up in a reconnect within the session, with such a command sent as the host serves it, leaves
  no peer rolled back below a verified tick, desynced or with a different end state. The estimate takes another
  player's command with the bound on it and not with the bound one tick below it, and allocates nothing while it
  looks below one. Controls keep their results: a command within the bound still puts the first own command past it,
  and late joins and reconnects with no such command roll no peer back.

## [0.19.0] - 2026-12-09

### Fixed

- **A peer-to-peer player whose link fails for good with commands in flight no longer stops the match.** When the
  host had run past a guest on a prediction of it — the guest's loop had stalled, or its commands came late — and the
  guest's link failed with commands still on the way for those ticks, nothing filled them: the host fills a dropped
  player from its current tick on, the quorum-miss watchdog passes a disconnected player by, and a player that does
  not come back never sends them again. The host and every other peer stopped verifying there, and the chain-stall
  watchdog ended the match after its threshold (2500 ticks with the default settings). A late joiner past its join
  tick did the same. The host now fills those slots too, in the frame it learns of the drop, and seals them like its
  other fills for a player that is gone, so a late arrival of the player's command does not replace one on a single
  peer. A player that reconnects within the session loses the inputs it had sent for those ticks, as for ticks the
  host filled while it was away; before, it sent them again.
- **A peer-to-peer late joiner is not waited for, presumed dropped or filled before its join tick.** A rollback
  restores the roster of the tick it goes back to, and the late joiner comes back in at its join tick as the peer
  re-simulates, but the verified chain checked every tick against the roster of the moment. After a rollback from
  past a late joiner's join tick to before its first command — as when its full state diverged, or its commands
  reached the others late — the verified chain waited for the late joiner at ticks nobody sends its inputs for. With
  the quorum-miss watchdog on, the host presumed it dropped and filled those ticks, which the other peers had already
  run without it: they desynced and came back only through resyncs. With the watchdog off (`QuorumMissDropTicks` 0),
  the verified tick stopped for good. The watchdog also presumed a late joiner dropped, and filled its ticks before
  its join tick, when the verified tick stopped there for another player's sake, with the same desyncs. Every peer
  now knows a late joiner's join tick once it holds the join command: the verified chain does not require the late
  joiner before that tick, and the host's watchdog and its fills for a player that is gone leave those ticks alone.
- **A peer-to-peer player whose app restarts to reconnect no longer puts its own input where the host holds
  another.** An app restarted to reconnect (`KlothoConnection.Reconnect`) went on from the full state's tick as if it
  had sent nothing: its first inputs, and the empty commands it sends as its catch-up ends, went to ticks at which
  the host still held what the old app had sent. The host and the other peers kept that; the player ran its own. A
  guest that had sent ahead, with a raised extra delay, and a late joiner that had sent at its join tick and dropped
  before it, then ran other commands there than every other peer, and its state diverged from theirs. It now goes on
  after the newest tick at which the host holds its command, as a reconnect within the session does: the full state's
  `NewestHeldTick` comes with the reconnect (`ReconnectPayload.FullStateNewestHeldTick`), and nothing the player
  sends lands at that tick or before.
- **A peer-to-peer reconnect request that reaches the host with the drop no longer stops the match.** When the host
  took the request in the same poll as the drop, it served the full state before it had filled the slots the old link
  left empty — ticks it had run past on a prediction of the player, whose commands were still on the way. An app
  restarted to reconnect never sends those again: the host and every other peer stopped verifying there until the
  chain-stall watchdog ended the match, as seen for a late joiner past its join tick. The host now holds such a
  request for a frame: its fill runs first and seals those slots, and the request is checked again before it is
  served.
- **A peer-to-peer late joiner's slots before its join tick no longer run on some peers only.** As its catch-up
  ended, a late joiner sent empty commands for the ticks from its current tick on, and the host filled a late joiner
  whose link had failed from the host's current tick on — before the join tick, when the catch-up ended or the link
  failed early enough. No peer waits for a late joiner before its join tick, so a peer that took such a command
  before it ran the tick ran the late joiner there and a peer that took it after did not: with a link that carries
  messages late, or after a long catch-up, the peers desynced at those ticks. A late joiner that reconnected within
  the session before its join tick desynced the others the same way, and they came back only through resyncs. A
  simulation that does not report participants (any `ISimulation` but `EcsSimulation`) also kept the late joiner in
  its own roster: it waited for and predicted itself before its join tick. Now no peer takes a late joiner's command
  for a tick before its join tick, whoever sent it and whenever it arrives, and no peer waits for or predicts the
  late joiner there, the late joiner included. The empty commands it sends as its catch-up ends, and those it sends
  when nothing was pressed, start at its join tick, and the host fills a late joiner that is gone from its join tick.
- **A peer-to-peer late joiner whose app restarts before its join tick no longer sends inputs for ticks before it.**
  An app restarted to reconnect (`KlothoConnection.Reconnect`) did not know the join tick: its inputs went to the
  ticks it aimed at, and every peer ran them before the join that seeds the late joiner's join-time state — what the
  command floor of a late join prevents. The host's reconnect accept now carries the player's join tick
  (`ReconnectPayload.JoinTick`), and the new app holds it as a late join does: its inputs go to the join tick at the
  earliest, and it sends nothing for a tick before it.
- **A peer-to-peer player that issues more reliable commands in one frame than a tick takes no longer stops
  verifying.** The host keeps at most `MaxReliableCommandsPerTick` reliable commands of a guest per tick (64 by
  default), so a peer moves a reliable command that finds its tick full to the next tick with room. The peer's own
  input moved with it: when the reliable commands went out before the frame's input, the peer never sent anything for
  the tick they started at, and when they spread over three ticks or more, nothing for the ticks between either,
  whichever went first. The same happened when they were the first input after a corrective reset. The peer stopped
  verifying there and the chain-stall watchdog ended its match after its threshold (2500 ticks with the default
  settings); when the host issued them, every peer stopped and the match ended. Only the reliable commands move now:
  the peer's input stays at the tick they started at, and every tick they pass gets the peer's input.
- **A peer-to-peer peer being caught up no longer runs a host's system command twice.** A system command the host
  issues that is neither a join nor reliable — one a game defines — reaches every connected peer as the host issues
  it, and a peer the host is catching up gets it again in the host's catch-up batches; a guest that resyncs can get
  it in two of them. A late joiner, a guest that resynced or reconnected within its session, and an app restarted to
  reconnect then held and ran it twice when its tick was at or past the peer's full state and the catch-up reached
  it. A command that changes state put that peer out of step with the others: it desynced and came back only through
  resyncs. Such a peer now drops a catch-up copy of such a command that matches, one to one, one it already holds for
  the tick, so it holds as many of each as the host, a command the host issued more than once in a tick included.
  Reliable commands and joins were not affected: a peer already drops a second one.
- **A peer-to-peer peer no longer reports a desync that a rollback puts right.** A rollback that crosses a check tick
  runs it again and sends its hash again. When a peer took an input or a command for a tick before a check tick only
  after it had run the check tick — a late joiner's own join, a reliable command, a system command that reached it
  late — the hash it sent first differed from the one it sent after its rollback, and a peer that compared the first
  with its own reported a desync at once: an error line, `OnDesyncDetected` and a rung-1 rollback, with the default
  sync check interval too. A mismatch is now reported only if the tick's hashes still differ 8 ticks after it was
  first seen; one that a newer hash puts right meanwhile is not.
- **A peer-to-peer resync that puts a guest right no longer leaves a desync for the ticks before it.** A guest that
  applied a resync for a tick kept its own hashes for the ticks before it, computed while it had diverged, and
  compared them with the host's that arrived after the apply; the host kept the hashes the guest had sent before,
  and compared them with its own when a rollback computed them again. Both reported a desync once the guest was
  right, and the guest asked for a resync again. A guest that applies a resync now drops the host's hashes for the
  ticks before the state's tick, as after a corrective reset or a late join, and a host that serves a player a full
  state drops that player's hashes for the ticks before it, those it holds and those that arrive after.
- **A peer-to-peer late joiner whose loop stops after its full state now follows the host.** The host ended a late
  joiner's catch-up as soon as it had sent the inputs through the catch-up's end tick, whether the late joiner was
  running or not. A late joiner whose loop stopped after it took its full state ran out of catch-up inputs when it ran
  again and left catch-up mode as far behind the host as it had stopped: with no input it stayed that far behind; with
  input, its commands reached the others after they had run those ticks, the quorum-miss watchdog took it for dropped
  and filled its slots, and every peer rolled back again and again and asked for resyncs. One held back for a shorter
  time, or on a link that carries messages 10 frames late or more, ran its join tick's slot differently on different
  peers, which desynced them. The host now keeps the catch-up going, sending verified inputs and standing in for the
  late joiner, until the late joiner tells it its catch-up has ended (`CatchupCompleteMessage`), and every peer, a
  spectator too, waits for and predicts a late joiner at its join tick as at the ticks after it. A catch-up that cannot
  outrun the host (`CatchupMaxTicksPerFrame` 1) ends when its gap has not reached a new low for 3 frames, with the lag
  it has. An app restarted to reconnect whose loop stops after its full state is caught up the same way; a guest that
  reconnects within the session, or resyncs, tells the host as it applies the full state. `OnLateJoinActivated` comes
  once the late joiner has caught up — for one that was held back, later than before.
- **A peer-to-peer host no longer stands in for a late joiner before its join tick.** When a late joiner reconnected
  within the session before its join tick, the host's catch-up for it sent empty commands in its name from the reconnect
  on, every frame up to the join tick — 30 to 100 messages a match that every peer dropped, since no peer takes a late
  joiner's command before its join tick. The host now stands in for it from its join tick on.
- **A peer-to-peer guest that resyncs, reconnects within the session or applies a corrective reset late no longer
  leaves every peer rolling back to the end of the match.** Such a guest starts again from the full state's tick while
  the host has moved on by the guest's link and by the frames it took to apply the state, and nothing brought it back
  up: time sync only ever slows a peer that is ahead. When that lag plus the link came to more than the guest's input
  delay and extra delay — a stall of the guest's loop before it applied the state longer than its link plus 6 frames,
  or a link of 15 frames on its own, with an extra delay that covers the round trip — its inputs reached the others
  after they had run those ticks, and the host and every other peer rolled back every frame, 2 to 15 ticks deep, until
  the match ended. The guest now runs one tick more per tick interval, at most one a frame, for up to 160 intervals
  after the state (4 s at the default 25 ms), while time sync reads it as behind (an estimate from fresh samples after
  40 intervals, half of it run at a time), and ends within its link of the host. The window counts time, not frames,
  so it lasts as long and catches up as fast at any frame rate. In a match of four peers it stays about its link
  behind, which an extra delay that covers the round trip absorbs.
  - Not yet covered: in a release build, a frame of 125 ms or more (5 tick intervals at the default 25 ms) while the
    guest catches up after a resync can leave a match of four peers on a link of 4 to 12 frames rolling back to the
    end. A debug build and the editor, which run at most 3 ticks a frame, are not affected. Its cause is not yet
    known, and a fix follows separately.
- **A peer-to-peer peer that is ahead while no input is pressed no longer swings around the others to the end of the
  match.** Time sync holds such a peer back by half its frame advantage, read as a mean over its last 40 frames that
  trails the true advantage; when a wait ended, the next one re-armed on that mean and held the peer back again, past
  level. With two peers each overrun was the other's lead: a lag of 4 ticks or more between them — after a guest
  resyncs, or, in a debug build or the editor, after a peer's loop stalls — became a swing of 30 to 55 ticks that
  never ended, and once input started, the peer ahead rolled back in almost every frame until the match ended. Three
  peers did the same after longer stalls. A wait that uses up its budget now clears the advantage samples, so the next
  one reads only those taken after it: two peers settle within 2 ticks of each other, and three no longer swing or
  roll back.
- **A peer-to-peer guest that stalls before it applies a resync's or a reconnect's full state no longer leaves a false
  desync on the other peers.** The host stands in for a guest that resyncs or reconnects within the session with empty
  commands until the guest's catch-up ends, and the guest sent its own commands from its join tick on — the full
  state's tick plus its input delay and extra delay. When the guest's loop stopped between taking the state and
  applying it for longer than that delay, or its link was long, the host had stood in at ticks the guest then sent its
  own commands for: every peer verified those ticks on the stand-in, then took the guest's command in its place and
  rolled back below its verified tick. A check tick among them was run again at different frames on different peers,
  and the hashes compared at the end of the confirm window came from different runs: the peers reported desyncs, which
  could go on to a resync. The host now stands in for a guest that resyncs below its join tick only. A guest that
  reconnects within the session sends its `CatchupComplete` once the update that applied the state has taken in the
  messages that came with it, and starts its own commands after the newest of its slots the host stood in for there,
  behind empty commands for its input delay and extra delay, as a late joiner does; when that tick is more than
  `MaxRollbackTicks` + 10 ticks ahead of its current tick, it starts at its current tick as before.
- **The peer-to-peer quorum-miss watchdog no longer presumes a player dropped while its commands still arrive.** A
  player whose loop stalled without a full state — in a debug build or the editor, or on a long frame — resumes behind
  the host, and its commands arrive for ticks the host has run on a prediction of it. The watchdog presumed such a
  player dropped once the verified tick had waited for it for the threshold, and filled its ticks ahead of its
  commands: those commands then landed on the fills after every peer had verified the ticks, and the peers desynced.
  The watchdog released a player only for a command at or past the stall tick, which a player that far behind does not
  send, so it stayed presumed dropped and the desyncs went on to resyncs. The watchdog now presumes a drop only once
  no command of the player has reached the host for a silence gate as well, and a presumed-dropped player's command on
  a tick the host stood in for with an unsealed empty command releases it.
- **A peer-to-peer guest that reconnects or joins late no longer has its first commands land on the host's stand-ins.**
  The host stands in for a guest whose catch-up runs, with empty commands at its own current tick, until the guest's
  `CatchupComplete` arrives. The stand-ins it sends after the catch-up batch never reach the guest, which drops commands
  of its own player from the network, and the guest's first commands could land on their ticks: every peer had verified
  those ticks on the stand-in, then took the guest's command in its place and rolled back below its verified tick, and a
  reconnect within the session held up for 40 frames on a long link left desyncs. The guest now also sends empty
  commands up to the newest tick at which it holds another player's command, plus 6 ticks after a late join or for an
  app restarted to reconnect and 2 after a reconnect within the session (there while that tick lies within
  `MaxRollbackTicks` + 10 ticks of its current tick), and a guest that reconnects within the session starts its own
  commands past the last one it sent before the drop. While the extra delay covers the round trip the host's stand-ins
  lie below that tick; on a link whose round trip it does not cover — before a round trip is measured, or past its cap —
  some still meet the guest's commands. The guest's first input after its catch-up lands that much later: 2 ticks on a
  reconnect that is not held up, up to about 30 on one held up on a long link.

### Changed

- **A peer-to-peer sync hash mismatch is reported 8 ticks after it is first seen, if it still holds.** The
  `[Desync][Diag]` classification line, `OnDesyncDetected` and the rung-1 rollback of a real desync come 8 ticks of
  the local clock later (`SyncHashMismatchConfirmTicks`), and the rollback, to the same last matched check tick, runs
  8 ticks more. `OnSyncHashCompared` still fires on every comparison as it comes, and a mismatch still vetoes its
  tick as a rollback anchor at once. A divergence that heals within the 8 ticks is not reported by the peer that saw
  it, and a full state applied meanwhile drops what is held. A Debug build logs a `[Desync][Diag] … held until tick`
  line when a mismatch is first seen.
- **The peer-to-peer quorum-miss watchdog waits for a player to fall silent.** Besides the player's input missing at
  the stall tick for the threshold, no command of the player may have reached the host for max(threshold,
  `MaxRollbackTicks` − 5) host ticks — 45 with the default settings. A player that goes silent for good is presumed
  dropped later than before (about 18 frames later on a one-frame link), and the other peers run on a prediction of it
  meanwhile; the host does not stop. A presumed-dropped player's command on a tick the host stood in for with an
  unsealed empty command releases it, as one at or past the stall tick did.
  - Not yet covered: a player that leaves for good while its commands trail the host's tick by about 4 ticks or
    more — as after its loop stalls — is now presumed dropped past the other peers' rollback window. They roll back
    only part of the way and desync, and each comes back through a resync or two. That follows separately.

### Compatibility

- **Wire format change — every peer, spectator and client must run the same build as the host or the server; mixed
  builds are not supported.** `ReconnectAcceptMessage` carries `JoinTick` at the end. A peer of an earlier build
  reads a reconnect accept from a host of this build and goes on as before. A peer or client of this build cannot
  read a reconnect accept from a host or a server-driven server of an earlier build: its reconnect does not finish.
  `CatchupCompleteMessage` (96) is new: a peer-to-peer guest of this build sends it to the host as its catch-up ends.
  A host of this build keeps catching up a guest of an earlier build, which never sends it, until the guest's link
  drops.

### Tests

- **Host fills for a player that is gone, and a late joiner before its join tick.** Twenty-seven new dotnet tests; on
  0.18.0 nineteen fail and the seven that read the join tick do not build. A guest that had stalled and whose link
  fails for good with commands in flight leaves the host and the other guest verifying with no desync, and running
  after 2700 frames, and a late joiner past its join tick whose link fails for good leaves the others verifying, with
  a command every tick and with none. The slots in flight are filled and sealed in the frame of the drop; six forms
  in which the guest comes back keep every peer verifying with no desync. A late joiner whose full state diverged,
  rolled back past its join tick, is not presumed dropped before it, and the other guests do not desync or ask for a
  resync; with the watchdog off, every peer keeps verifying. Guests that roll back below a late joiner's join tick
  because its commands come late keep verifying with no resync. A late joiner held back while another guest stops
  sending is not presumed dropped or filled before its join tick, and the other guests do not desync. Every peer
  holds the same join tick once the join reaches it, through rollbacks, full states and repeated joins; a reconnect
  adds none and stopping the engine clears it. Controls keep verifying as before: a guest dropped with nothing in
  flight is filled from the current tick on, each slot once, and the late joiners past their join tick that reconnect
  now cover all 128 runs of link latency, reconnect hold and extra delay.
- **An app restarted to reconnect, and a reconnect request that comes with the drop.** Twenty-nine new dotnet tests;
  on 0.18.0 twenty-three fail. Across 80 runs of link latency, reconnect hold and extra delay, a guest whose app
  restarts verifies its own slots as the host does, at their first verification and their last, with no desync, and
  sends nothing at or before the newest tick at which the host holds its command; its new engine starts from that
  tick. A late joiner whose app restarts, before its join tick or after it sent there, verifies its slots as the host
  does with no resync. A late joiner past its join tick whose request reaches the host with the drop, with commands
  in flight, leaves every peer verifying, and running after 2700 frames, and with a continuous input nobody asks for
  a resync: the host holds the request for a frame and serves it once its fill has sealed those slots. A held request
  whose connection closes is not accepted, and one past the reconnect window is refused. Controls keep their results:
  a request after the fill is served as it comes, and guests and late joiners that reconnect within the session, or a
  restarted app that sends nothing, keep verifying.
- **A late joiner's slots before its join tick.** Eighty-six new dotnet tests; on 0.18.0 seventy-nine fail and the
  seven that read the join tick or the new field do not build. Across 24 runs of link latency, join delay and input,
  16 after a long catch-up and 8 in which the late joiner's link fails during its catch-up and comes back, no peer
  runs a command of the late joiner before its join tick, at a tick's first run or its last, nobody asks for a resync
  and every peer keeps verifying. A simulation that does not report participants neither runs nor predicts the late
  joiner before its join tick on the late joiner itself, including when it does not hold its join as its catch-up
  ends. A late joiner sends nothing before its join tick as its catch-up ends, and the host fills one that is gone
  from its join tick. Ten forms of a late joiner that reconnects within the session before its join tick, and 36 runs
  of one whose app restarts, keep every peer verifying with no resync and the late joiner's slots below its join tick
  as the host's; the new app's command floor is its join tick and it sends nothing below it. On the engine, a command
  of a player before its join tick is not taken on arrival, in a catch-up or as the player's own, and no roster holds
  the player there; a player with no join tick is taken at any tick; a late joiner sends no automatic empty input
  before its join tick and its first input goes there; a server-driven client keeps what the server sends. The
  reconnect accept keeps the join tick on the wire, and an earlier build's message is not read. Existing tests of a
  late joiner's catch-up, of one reconnected past its join tick and of guests rolled back below one now count from
  the join tick.
- **Reliable commands past the per-tick cap.** One hundred and three new dotnet tests; on 0.18.0 fifty-five fail. A
  guest, the host and a late joiner — at its join tick as its catch-up ends or four frames on, and past its join tick
  — that issue more reliable commands in one frame than the cap takes (3, 2 and 65 against a cap of 2, 1 and 64) keep
  their input at the tick the commands started at, and with a spread over three ticks (3 against 1 and 5 against 2)
  at every tick the commands passed, with the frame's input before the commands, after them or not at all. Each
  reliable command runs once on every peer, the host disconnects nobody and drops no reliable command as past, the
  quorum-miss watchdog stays off, and every peer keeps verifying with no desync; an input issued after the commands
  takes the tick they started at. Reliable commands issued as a raised delay drops after an overflow are not dropped
  by the host and never go to a lower tick, and an overflow right after a corrective reset — in the reset callback,
  by the host, or as the first input past a dropped delay — leaves the input in place. Controls keep their results:
  an input issued before a one-tick spread, and reliable commands within the cap.
- **A host's system command and a peer being caught up.** Sixty-one new dotnet tests; on 0.18.0 fifty-seven fail. A
  late joiner across 18 runs of link latency, a pause of its loop and the frame the host issues at, a guest that
  resyncs across 6 runs in which both its first catch-up batches carried the command, an app restarted to reconnect,
  and a guest that reconnects within its session with the command issued before its full state run a host's system
  command once, hold it once and keep verifying with no desync; with the command hash, 17 of those runs see no desync
  and no resync but the guest's own. A tick at which the host issued the same command twice and another once runs all
  three on every peer, the late joiner included, and a corrective reset during a catch-up, before or after the
  command, leaves it running once. On the engine, catch-up copies of a command the peer holds are stored only past
  those it holds, one to one and anew for each batch; a different command, a slot command, reliable commands, joins
  and a spectator's copies are kept as before.
- **Mismatches a rollback puts right.** Sixty-six new dotnet tests; on 0.18.0 forty-five fail. A late joiner whose
  own join lands just before a check tick and reaches it after that tick (9 runs of join frame and link latency), a
  reliable command a late joiner issues on a check tick (2 runs), and one it issues right after its catch-up with
  links on the other guests (16 runs of link latency, extra frames and relaying) leave every peer with no desync, no
  error and no resync, and every peer runs the command. A divergence that persists is reported 8 ticks after it is
  first seen, rolls back to a tick before it and reaches a resync (6 runs of check interval and guest link); while
  the host holds its mismatch, matches with another guest for later ticks do not move its rung-1 target past the
  divergence. A newer hash the host loses leaves the older mismatch reported in its time (9 runs). Mismatches held
  while a resync is awaited are not reported in the frame it is applied, and a resync that puts a guest right leaves
  neither the guest nor the host a report for the ticks before it, nor the guest a second request (9 runs). A
  divergence a rollback puts right reaches no resync and every peer follows (12 runs). Holding a mismatch and
  comparing it again allocates nothing. Existing tests: a reliable command that reaches every peer after a check tick
  now also leaves no desync and no error (four of its six runs fail on 0.18.0), the desync right after a leave logs
  one error line instead of two, and the host's check of the messages a guest sends it sends the sync hash before the
  full state request.
- **A late joiner held back after its full state.** One hundred and thirty new dotnet tests; before this change, with
  the new message taken out, ninety-one of the 128 that remain fail. A late joiner held back for 10 to 70 frames after
  its full state (40 runs of hold, link latency, input and participant tracking) follows the host with a lag of at most
  8 ticks plus its link latency, with no desync, resync or watchdog fill, and every peer last runs its slots alike. On a
  link 10 to 15 frames late every peer keeps in step, and with an extra delay that covers the link's round trip (12
  runs, links 6 to 15) the late joiner's own commands that reach the host for ticks it stood in for change nothing.
  Every peer runs the join tick's slot alike (6 runs). A catch-up at 1 to 3 ticks a frame ends, and the host's catch-up
  with it (32 runs); a late joiner behind the host with an input every tick ends the host's catch-up with one marker;
  one whose link fails while it is held back ends it too, and the others keep verifying; a spectator follows the host
  with the host's state (4 runs); the empty inputs a late joiner sends as its catch-up ends reach past the slots it
  holds from the host's catch-up (2 runs). A late joiner that reconnects within the session before its join tick gets no
  stand-in before it (8 runs), and an app restarted to reconnect that stops for 40 or 60 frames after its full state
  follows the host with no desync, resync or watchdog fill (12 runs). The host drops a marker naming another player, or
  from a peer it runs no catch-up for, and logs once per peer; sending and taking the marker and counting a catch-up's
  frames without progress allocate nothing. Existing tests: the spectator that cannot roll back to a late system
  command's tick loses its snapshots once it has verified that tick; guests rolled back below a late joiner's join tick
  with no input of their own expect that rollback on g1 only; and the guests get a late joiner's commands before its
  join tick from the test, after they ran the tick, when it reconnects within the session before its join tick.
- **A guest that applies a full state mid-match.** Three hundred and forty-five new dotnet tests; before this change
  two hundred and sixteen fail. With an extra delay that covers the guest's link round trip, a guest that resyncs
  (17 runs of peers, link latency and a stall before it applies the state), reconnects within the session (32 runs,
  back after 2 or 20 frames) or applies a corrective reset late (15 runs) leaves no peer rolling back in the last 200
  frames, with no desync or resync and every peer following, and ends at most 4 ticks ahead of the host and at most
  its link plus one behind; each run checks that the guest's inputs reached the host late after the state and that
  the host rolled back then. With two peers the guest is never more than 4 ticks ahead (28 runs). A guest that
  resyncs sends its own commands for every tick once, with its extra delay unchanged, and runs at most two ticks a
  frame (17 runs each). With no full state the guest runs level with the host (4 runs), one whose loop stops again
  after the window stays behind by the stall (2 runs), and a late joiner's or a restarted app's catch-up end leaves
  it about its link plus the catch-up's end threshold behind the host (5 runs). At 2 and 4 frames a tick, with the
  frames, the link, the stall and the hold that many times as many, the guest that resyncs (30 runs), reconnects back
  after 20 ticks' time (30 runs) or applies a corrective reset late (30 runs) follows the same way, and with two
  peers it is never more than 5 ticks ahead (56 runs). One frame of 5 tick intervals while the window is open — 38,
  60 or 158 intervals after a resync's state, at 1 or 4 frames a tick, with two or three peers (60 runs) — runs at
  most one tick more than the host's in that frame, and the guest follows. Opening the window, warming up,
  estimating and taking ticks allocate nothing, at 1 and at 4 frames a tick.
- **A peer-to-peer peer that holds back after a shake.** Eighty-three new dotnet tests; before this change forty fail.
  With two peers and no input, once a guest's stall (12 runs), or the host's stall or a guest's resync (6 runs), has
  left a lag of 4 ticks or more that a peer holds back to close, the lag swings by at most 2 ticks in the last 200
  frames and ends within 2 ticks; with input starting after the shake, no peer rolls back in the last 200 frames (10
  runs). With three peers, after a guest's stall or resync, with and without input (30 runs), the lag swings by at
  most 2, the guest's lag and link stay within its delay, and no peer rolls back. Controls keep their results: stalls
  below the throttle's threshold (12 runs), peers that press every tick and never hold back (4 runs), and input that
  stops after the shake (8 runs). The frames of a wait, through the one that uses up its budget, allocate nothing.
  Existing tests: in the four in which a corrective reset moves a guest back, the host resets 3 ticks earlier, so that
  the guest's last sent tick still falls on a check tick or a batch end.
- **A player stood in for while it still sends.** Two hundred and forty-one new dotnet tests; before this change
  seventy-six fail. A guest that resyncs (30 runs of peers, link latency and a stall before it applies the state) or
  reconnects within the session (18 runs) leaves no desync, no rollback below a verified tick on the host or the other
  guests and the same state on every peer, and the host keeps verifying; a run whose stall and link pass the guest's
  delay checks that the host had stood in for the guest past its join tick before it applied the state, and every run
  that the host ran the guest's commands afterwards. A player that pauses without a full state, with no extra delay
  for its link (30 runs), or for less than the silence gate (52 runs), leaves no desync and no watchdog left on; one
  behind on a long link (4 runs) is not presumed dropped, and one silent past the gate (6 runs) is released once its
  commands arrive. Controls keep their results: a full state with no stall and a late corrective reset (22 runs) and
  no input (24 runs) leave no desync, a reconnect stalled past the rollback window (16 runs) or on a long link (12
  runs) ends with the same state on every peer, a player silent for good is presumed dropped while the host keeps
  verifying (22 runs), and a disconnected player is stood in for while the peers keep verifying (4 runs). Noting a
  command, the silence gate, the stop of a resync's stand-in and the first own tick of a reconnect allocate nothing.
  Existing tests: eight that hold a player silent for the watchdog hold it past the gate, and two of them now expect
  the watchdog once the silence reaches max(threshold, 45).
- **A guest's first commands after the host's stand-ins.** One hundred and twelve new dotnet tests; before this change
  forty fail. A guest that reconnects within the session, held up for 40 frames on a link whose round trip its extra
  delay covers (8 runs of peers, link latency and the drop's length) or for up to 20 frames on a long link (18 runs),
  leaves no desync, no rollback below a verified tick on the host or the other guests and the same state on every peer,
  and the host keeps verifying. A late joiner held back after its full state (19 runs of catch-up speed, hold and link
  latency) rolls no peer back below a verified tick and leaves no desync, resync or watchdog. With no extra delay pushed
  (24 runs) a reconnect leaves no desync and the same state on every peer, and on a link past the extra delay's cap (8
  runs) the match ends with the same state on every peer and no watchdog left on. A run with a precondition checks that
  the host had stood in for the guest at or past its join tick — for a late joiner on a late link, the end of its
  catch-up — before its marker arrived. Controls keep their results: a reconnect or a resync barely held up (24 runs)
  leaves no desync while the host keeps verifying, and a reconnect held up for 60 frames (10 runs) leaves no desync. The
  estimate of how far the host's stand-ins run allocates nothing.

## [0.18.0] - 2026-12-05

### Fixed

- **A peer-to-peer late joiner that sent at its join tick and reconnects before it no longer desyncs the match.** A
  late joiner's commands go to its join tick until that tick comes. If its link failed after it had sent one there
  and it reconnected within the session before its join tick, the reconnect's full state cleared its input buffer,
  and its next input went to its join tick again. The host and the other peers already held the earlier input there
  and kept it; the late joiner ran the new one. When the two differed the peers desynced at its join tick and came
  back only through resyncs. A resync the late joiner asked for itself before its join tick did the same.
- **A peer-to-peer guest whose last commands are lost with its link keeps verifying after it reconnects.** A guest
  that sends further ahead than the host — a raised extra delay — can lose the commands still on the way when its
  link fails. After it reconnected within the session it went on from the last tick it had sent, so nothing filled
  the ticks the host never got: the host's catch-up for it ends at the newest tick the host holds, and the
  quorum-miss watchdog's fill reaches the host and the other peers but not the guest, which drops its own commands
  when they come back to it. The host and the other peers stopped for the watchdog's threshold (20 ticks with the
  default settings); the guest's verified tick stopped for good while its current tick ran on, predicting, and the
  chain-stall watchdog ended its match after its threshold (2500 ticks with the default settings).

  With a reconnect's or a resync's full state, a peer-to-peer host now sends the newest tick past its last verified
  tick at which it holds the receiving player's command (`FullStateResponseMessage.NewestHeldTick`). An empty command
  that a real input would replace — one the host filled in while the player was away, or one the player sent — does
  not count. The peer, whose inputs the full state clears, goes on after that tick: it puts no input where the host
  already holds one, not even an empty one, and it sends again the ticks after it that the host never got. Its first
  input after the full state may land a tick later than before, as after a corrective reset.

### Compatibility

- **Wire format change — every peer, spectator and client must run the same build as the host or the server; mixed
  builds are not supported.** `FullStateResponseMessage` carries `NewestHeldTick` at the end. A peer of an earlier
  build reads a full state from a host of this build and goes on as before. A peer, spectator or client of this build
  cannot read a full state from a host or a server-driven server of an earlier build: its late join, reconnect or
  resync does not finish, a server-driven client never starts the match (it waits for the first full state), and a
  peer-to-peer peer cannot apply the host's corrective resets.

### Tests

- **A full state that clears a peer's inputs.** Fifty-one new dotnet tests; on 0.17.4 twelve fail and the nine
  that read the new field do not build. A late joiner that sent at its join tick holds the host's command there
  after it reconnects before that tick, or asks for a resync itself before it, with no resync from any peer. A guest
  whose last command was lost with its link keeps verifying, with no desync and no watchdog fill — in one run of 400
  and one of 2700 frames, and across 64 runs of link latency, reconnect hold and extra delay, with a command every
  tick and with none. Across the same 64 runs, a guest that presses nothing after it reconnects holds, at each tick
  it verifies, the command the host holds there. A guest that reconnects while the host's extra delay is above its
  own puts its first input on the tick it aims at and loses none. A late joiner whose commands reach the host late
  keeps the host verifying after it asks for a resync itself. The host sends the newest tick it holds of the
  receiving player with a reconnect's and a resync's full state — below the full-state tick too, and leaving out the
  empty commands it filled in while the player was away — and the full-state tick − 1 to a spectator and with a
  corrective reset; the message keeps the new field on the wire, and an earlier build's message is not read.
  Controls keep verifying as before: late joiners whose join tick holds no other input, with no drop, and past their
  join tick across 120 runs; guests whose lost commands are not past the host's catch-up, with no drop, and that ask
  for a resync themselves.

## [0.17.4] - 2026-12-05

### Fixed

- **A peer-to-peer late joiner's roster before its join tick matches every other peer's.** A late joiner's roster —
  the players whose inputs it waits for and predicts — held itself from its full state's tick on, and so did any
  other late joiner accepted before it whose join tick had not come, while the other peers take a joiner in only at
  its join tick. Nobody sends a late joiner's inputs for the ticks before its join tick, so a rollback over those
  ticks waited for them:
  - two late joiners overlapped — the second accepted before the first one's join tick — and the first one's loop
    stopped right after its full state, as for a scene load: the second one's verified tick stopped where its
    catch-up ended;
  - a game rolled a late joiner back with `RequestRollback` to a tick between its full state and the end of its
    catch-up: its verified tick stopped there.

  Its current tick ran on, predicting, and the chain-stall watchdog ended its match after its threshold (2500 ticks
  with the default settings). The full state of a late join and of a cold reconnect now rebuilds the roster from the
  state, as the full state of a corrective reset or a resync has since 0.17.0, and the local player is no longer an
  exception: a late joiner comes into its own roster when its join runs — also after a corrective reset that takes it
  back before its join tick, where since 0.17.0 it stayed in. A late joiner that joined through
  `KlothoNetworkService.JoinRoom` without a `KlothoConnection` started with an empty roster and then held only
  itself, so its verified tick did not wait for the other players; it now holds them. This reads an `EcsSimulation`;
  with any other `ISimulation` a late joiner's roster stays as it was. The wire format does not change; the change is
  on the late joiner.
- **A peer-to-peer rollback to a tick before a player left no longer waits for that player.** A peer takes a player
  out of its roster when it hears of the leave, which is not tied to a tick. A rollback restored the roster of the
  tick it went back to, with the player still in it, and the peer then waited at every later tick for inputs nobody
  sends any more: its verified tick stopped right after the leave and the chain-stall watchdog ended its match — on
  the host, the match of every peer. Besides a game's own `RequestRollback`, two things rolled back past a leave:
  - a desync detected right after the leave: the recovery rolled the host and the guest back to their last matched
    sync check, before the leave;
  - a link delay that rose well above the input delay just before the leave, so that inputs sent before the leave
    reached a peer after it had heard of it.

  A rollback now leaves out a player the session no longer lists. A player that is disconnected but has not left
  stays in, as before. The wire format does not change; the change is on the peer that rolls back.
- **A peer-to-peer late joiner that leaves before its join tick no longer stops the match.** Every peer still runs
  its join command at the join tick, and again in a rollback to a tick before it, and the command put the player back
  into the roster although the session no longer listed it. Nobody sends its inputs, so every peer that ran the join
  after the leave stopped verifying at the join tick — the host always did — and the chain-stall watchdog ended the
  match. This took a `ReconnectTimeoutMs` shorter than the late join delay plus the rollback window (about 1.5 s with
  the default settings). A join now leaves out a player the session no longer lists; its participant slot is created
  as before. The wire format does not change; the change is on every peer.

### Tests

- **The roster as a function of the tick.** Fifty-four new dotnet tests; forty-three fail on 0.17.3. Two overlapping
  late joiners keep verifying while the first one's loop stops after its full state, and a late joiner rolled back to
  its full state tick keeps verifying. A late joiner's roster right after its full state is the session's players
  without it — through a `KlothoConnection`, through `JoinRoom`, as the second of two late joiners, and after a cold
  reconnect before its join tick — and every peer's roster is the same after the join tick. A guest or the host
  rolled back past a leave, a desync right after a leave, and a link delay rising from 0 to 8 or 12 frames up to 6
  frames before a leave keep the leaver out, with the host and the guest verifying and no desync. A late joiner that
  leaves for good before its join tick stays out of every roster, also across a rollback of a guest or the host to a
  tick before the join tick, and everyone keeps verifying. Overlapping late joiners that do not pause keep verifying,
  as on 0.17.3, and the second one's roster leaves the first one out, which it did not on 0.17.3. Controls keep
  verifying as before: a cold reconnect of a guest or of a late joiner past its join tick, a late joiner without
  participant tracking, a join that reaches a guest through a full state before the join tick, across rollbacks to
  either side of it, a rollback while a guest is disconnected but has not left, and an engine without a network
  service applying a late join's full state. The test of a late joiner reset before its join tick now checks that it
  is out of its own roster until its join runs, and that it keeps verifying.

## [0.17.3] - 2026-12-05

### Fixed

- **A peer-to-peer peer runs a join or a reliable command that reaches it after it ran the command's tick.** A
  system command — a join, or a reliable command — has no prediction, so its arrival never rolled back, and the
  verified chain looks only at the players' inputs. A peer that stored one after it had run its tick did not run
  it, unless a rollback for another reason covered that tick:
  - a late joiner built after its connection's poll returned, with a link delay of 2 frames or more, got its own
    join only in the host's catch-up batch, which carries the ticks the host has verified;
  - a guest that reconnected — cold or within the session — while a join was pending, and a late joiner that
    joined while another one's join was pending, got that join the same way;
  - a late joiner with no link delay got its own join late when the host verified the join tick late, as while
    another guest resynced;
  - a reliable command a late joiner issued right after its catch-up went out on its join tick, and the other
    peers got it after they had verified that tick.

  In a game whose state a join changes, that peer saw a desync at its next sync check and the desync recovery ran
  the join, with errors logged and a desync on the host too; otherwise that peer alone left the player, or the
  reliable command, out to the end. Unity's and Godot's session flows build a late joiner inside the connection
  callback, which gets its own join in time; the other cases do not depend on when a peer is built. A peer that
  stores a system command for the first time after it ran the command's tick now rolls back to that tick, for a
  command from the network or from a catch-up batch, at or above the tick of the last full state it took — for a
  late joiner, the tick its catch-up ended. A command below that is already in that state and is not run again, as
  before; so is one that reaches a late joiner while it is still catching up, or reaches a peer from the network
  past its rollback window (`MaxRollbackTicks`), which that peer does not run, as before. A Synced event raised on a
  tick whose Synced events were already dispatched is reported through `OnSyncedEventDivergence` (`Added`). The wire
  format does not change; the change is on the receiving peer.
- **A peer-to-peer spectator runs a reliable command the host stores after it sent the spectator that tick.** The
  host sent each spectator a tick only once, so a reliable command that reached the host late never reached a
  spectator; in a game whose state such a command changes, the host ran it through its desync recovery and the
  spectator kept a different state to the end. A host rollback over ticks it already sent a spectator now sends them
  again, and the spectator re-runs from the tick of a system command it stores for a tick it ran — within its
  snapshot ring, as for its other rollbacks. When its ring no longer holds that tick, the command is not run there,
  and the ticks the spectator predicted are still corrected. A system command other than a join or a reliable one
  that comes again for a tick the spectator confirmed is dropped rather than run twice.
- **A peer-to-peer late joiner whose input delay rises before its first command keeps verifying.** When its catch-up
  ends, a late joiner sends empty commands for the ticks up to where its own commands start. When its delay rose
  before its first command, that command went further ahead and the ticks between were not filled: the gap fill
  that covers them goes on from the last command the peer itself sent, and the late joiner had sent none. Its
  verified chain stopped at the last of those empty commands, with no error, to the end. A late joiner's commands
  now go on from the last of those empty commands: the ticks after them are filled, and no command goes below them.

### Changed

- **A peer-to-peer host drops a guest's reliable command for a tick below one that guest already sent.** It is not
  stored and not relayed; the host counts it and logs the first one from each guest, and the guest stays connected.
  An honest guest's command ticks never go back — a late joiner's go on from the empty commands it sends when its
  catch-up ends, also when its delay drops right after. Without the check, a guest could put a reliable command on a
  past tick and make every peer, which now rolls back for a system command that reaches it late, re-run up to its
  rollback window each time.

### Tests

- **System commands that arrive after their tick.** A hundred and twenty-nine new dotnet tests; seventy-six fail on
  0.17.2. A late joiner built after its connection's poll with a link delay of 2 to 10 frames, a guest that
  reconnects cold or within the session while a join is pending, a second late joiner, and a late joiner whose join
  the host verifies late run the join, with no desync and no error — with the participants in the state hash, tracked
  without it, or neither. With every peer hashing its commands, the last one rolls back once, to its join tick,
  instead of seeing a desync. A reliable command a late joiner issues right after its catch-up runs on every peer,
  also when its delay drops then — the host drops none of them — and a late joiner whose delay rises before its first
  command keeps verifying. A reliable command put below a peer's last full state tick, or in a late joiner's
  catch-up, is not rolled back for, and one above is. Controls run as before: a late joiner built in the connection
  callback — no rollback, also when a catch-up batch brings its join again — a reconnect with no link delay, and a
  reliable command from a running peer, with the peers' states equal. A system command that reaches a late joiner
  whose catch-up spans frames, or reaches a running peer past its rollback window, rolls nothing back and every peer
  keeps verifying. A spectator runs a reliable command the host stored late and ends with the host's state; one that
  cannot roll back to that tick skips no rollback and runs its predicted ticks again, and one that the host resends a
  system command of the game's own runs it once. The host drops a guest's reliable command below a tick it already
  sent — no peer stores it or rolls back for it, and the guest stays connected — and drops none on the honest paths:
  reliable commands past a tick's cap right after a catch-up, the first after a corrective reset, after an in-session
  or a cold reconnect, and a retry. A reliable command that changes the state reaches the other peers after they
  matched a sync check past its tick, with a sync check every 1, 2 or 5 ticks, and still runs everywhere without a
  resync. The late joiner of the existing catch-up-end recovery test now gets its desync from a state made to differ
  after its catch-up — it used to get it from the join it missed — and the test checks that its last matched sync
  check is its catch-up end before then.

## [0.17.2] - 2026-12-04

### Fixed

- **A peer-to-peer late joiner whose link fails before its first command keeps verifying after it reconnects.** A
  late joiner sends its first command only once its catch-up has filled its own inputs up to its join tick. If its
  link failed before then and it reconnected within the session, the reconnect's full state cleared its input
  buffer, and nothing filled its own inputs again:
  - the reconnect ended while it was still catching up, and the end of the catch-up skipped the fill;
  - the catch-up ended while the link was down, and the fill was lost with the link;
  - it came back after its join tick, and its first command went out further ahead than the host's fill for it
    reached — also when the link failed after the catch-up, in a game that leaves idle ticks to the automatic
    empty input.

  Its verified tick then stopped while its current tick ran on, predicting, and the chain-stall watchdog ended its
  match after its threshold (2500 ticks with the default settings). The other peers were not affected. After a full
  state that clears its input buffer, a peer-to-peer guest that has not sent a command of its own now fills its
  inputs from that tick with its next input, as a guest that has sent does from its last sent tick. It may send
  again an empty input the host already holds for it; the host keeps the first. The wire format does not change;
  the change is on the reconnecting peer.

### Tests

- **A late joiner reconnected before its first command.** Seventeen new dotnet tests; eight fail on 0.17.1. A late
  joiner keeps verifying, with the peers in agreement, when it reconnects during its catch-up, after a catch-up
  that ended while it was disconnected, or after its join tick — with empty inputs only, and with a command every
  tick and the command hash on. Controls keep verifying as before: a late joiner reconnected before its join tick
  after its catch-up, a guest reconnected while a late joiner catches up, the default join delay, a peer that had
  sent its own commands, and a late joiner that asks for a resync itself before its first command.

## [0.17.1] - 2026-12-04

### Fixed

- **A player past its reconnect window leaves the room even when its own reconnect request comes first.** A
  server-driven server and a peer-to-peer host check every frame for disconnected players whose reconnect window
  has run out, and take each out of the room. A reconnect request from the player itself that came in the frame
  its window ran out, ahead of that check — an in-session reconnect retrying to the end of the player's own
  window, or a cold start — was refused as timed out and also emptied the player's slot, so the check no longer
  saw the player: it stayed in the room, disconnected, and its leave was never reported. Since 0.17.0 only the
  player's own request, with its token, gets that far.
  - On a server-driven server the match went on with the player listed as disconnected to the end, on the server
    and on every client.
  - On a peer-to-peer host the host stopped filling the player's inputs while still waiting for them, and every
    peer's verified tick stopped. With the quorum-miss watchdog on, it presumed the player dropped after its
    threshold (20 ticks by default) and the player left one reconnect window later; with it off, the chain-stall
    watchdog ended the match (`ChainStallTimeout`).
  - The request is still refused as `TimedOut`, and the player now leaves in that frame, as it does when no
    request comes. The wire format does not change; the change is on the server or host.
- **A peer-to-peer guest that reconnects sees the host as connected.** The roster a host sends with a reconnect
  accept marked the host as disconnected: the host looked each player up among its disconnected-player slots,
  and an empty slot has player id 0, the host's. A guest that reconnected — within the session or on a cold
  start — then listed the host as disconnected in `Players` for the rest of the match; its engine was not
  affected. Looking a player up no longer finds an empty slot, on the peer-to-peer host and on the server-driven
  server, where no player has id 0. The wire format does not change; the change is on the host.

### Tests

- **Reconnect past the window, and the reconnect roster.** Fourteen new dotnet tests; nine fail on 0.17.0. On the
  server-driven server and the peer-to-peer host a player past its window leaves the room in the frame its own
  request comes, as in a frame without one; on the peer-to-peer host the other peers keep verifying with the
  quorum-miss watchdog on or off, and the watchdog puts nobody back. A reconnect accept's roster carries the host
  as connected; a guest reconnected within the session, also 100 ticks later, or from saved credentials sees the
  host connected, and one reconnected within the session sees a guest still disconnected as disconnected. Looking
  up player 0 among the disconnected-player slots finds nothing, with or without a disconnected player.

### Docs

- **`LateJoinDelaySafety`, `RttSanityMaxMs` and `MinStallAbortTicks` are listed with `SessionConfig`.** The
  specification listed them among the `SimulationConfig` defaults and named `SimulationConfig.MinStallAbortTicks`
  in the chain-stall watchdog; they are `SessionConfig` fields. The reconnect protocol now says what happens to a
  player whose request comes past the window.

## [0.17.0] - 2026-12-04

### Security — a reconnect is taken only from the player it names

- **What was wrong.**
  - A server-driven server and a peer-to-peer host took a reconnect request on the room's session magic, a
    disconnected player's id and the reconnect window, and on the device id only when the join had bound one.
    Every player in the room has the magic, and so does a peer that only reached the handshake: it is sent in
    `SyncRequest`, before the join's identity is validated. Such a peer could reconnect as a disconnected player
    and take its place, and the real player was refused as an invalid player when it came back. The identity
    validator does not run on a reconnect, so a lobby ticket did not cover this. Reported by @Muteless in #21.
  - A peer-to-peer host took such a request for a guest the quorum-miss watchdog had presumed dropped, whose
    connection was still alive, and disconnected the real guest.
  - The answer told who was disconnected: a request for a connected player was refused as an invalid player, one
    for a disconnected player was taken or refused for its device, and one past the window was refused as timed
    out.
  - A request naming player 0 with the right magic was matched to an empty slot of the disconnected-player
    pool. It was refused as timed out and took one off the disconnected count, so a player who was disconnected
    then stayed in the room, disconnected, after its reconnect window ran out.
- **What changed.**
  - The authority gives each player a random 64-bit reconnect token when it joins — in `SyncComplete` or
    `LateJoinAccept` — and sends it only to that player's connection; no roster, notification or relay carries
    it. A reconnect request carries it in `ReconnectRequestMessage.ReconnectToken`.
  - The authority checks the token right after the magic. A request without the named player's token is
    refused as `InvalidPlayer` whatever state that player is in, and changes nothing. It is logged once, as a
    warning without the token.
  - The token stays the same for the rest of the match, across reconnects: a player whose reconnect accept was
    lost on the way comes back with the same token. A player id given again before the match gets a new token.
  - `PersistedReconnectCredentials.ReconnectToken` and `ConnectionResult.ReconnectToken` are new. The client
    services save the token with the other credentials, and `KlothoConnection.Reconnect` presents it.
- **Compatibility.**
  - **Wire format change — the server and every client must run the same build.** `SyncComplete`,
    `LateJoinAccept` and `ReconnectRequest` carry the token at the end; `ReconnectAccept` does not change.
    With the server updated first, a client of an earlier build still joins and plays, but its reconnect
    requests are not read and it is disconnected; the game sees `TimedOut` after `ReconnectTimeoutMs`. A client
    updated first cannot join a server of an earlier build.
  - Credentials saved by an earlier build carry no token, so a cold-start reconnect with them is refused as
    `InvalidPlayer`.
  - The built-in `PlayerPrefsReconnectCredentialsStore` and `GodotReconnectCredentialsStore` save the whole
    object. A store of your own that copies the fields one by one must copy `ReconnectToken` too.

### Fixed

- **A peer-to-peer guest that a full state carries past a join waits for the joiner.** A corrective reset or a
  resync puts a guest at the host's state and tick. A guest that was still behind the tick a late joiner's
  `PlayerJoinCommand` runs at never ran it, so its roster — the players whose inputs it waits for and predicts —
  stayed without the joiner, with no error. It verified ticks without the joiner's inputs and predicted none for
  it, so a joiner input that reached it after it had run that tick caused no rollback there while every other peer
  rolled back. In our test, with the joiner sending inputs that differ and its link eight frames or more slow, the
  host and that guest desynced dozens of times and the guest kept requesting resyncs.
  - A peer-to-peer peer that applies a corrective reset or a resync now rebuilds its roster from the state it
    restored: the players that have a participant slot (`SessionParticipantComponent`) in it and that the session
    still lists. A late joiner stays in its own roster from its full state's tick on, as before.
  - This covers `EcsSimulation`. A simulation of your own that implements `ISimulation` directly keeps its roster
    through a full state, as before. The participant slots are the engine's: a game that removes one takes that
    player out of the roster of every peer that applies a full state.
  - The wire format does not change; the change is on the peer that applies the full state, so a guest needs this
    build.
- **A peer-to-peer guest that reconnects within a session comes back with the session's roster.** A disconnected
  guest runs no tick. When it reconnected it took the host's player list and full state and kept the roster it had
  when the link dropped. A late joiner that joined in between was missing from it, as above. A player that left
  for good in between — its reconnect timeout ran out — stayed in it: its inputs never came, and the reconnected
  guest's verified tick stopped with no desync, resync request or error. In our test it stood at tick 32 while the
  host verified tick 333.
  - The full state a reconnected guest applies now rebuilds its roster the same way: the joiner is in it, the
    player that left is not, and the guest keeps verifying.
- **A sync hash from before a peer-to-peer corrective reset is no longer counted as a desync.** Peers send their
  state hash at every sync-check tick, unreliably. A corrective reset drops the hashes a peer holds for the reset
  tick and later, but a hash a guest computed before the reset could still reach the host after it: for a check
  tick at or after the reset tick, when the guest ran ahead of the host, or for an earlier one, where the
  divergence that led to the reset showed. The host compared it with its own hash and counted a desync the reset
  had already repaired: an error in the log and a rollback or, when the check tick was at or before the reset
  tick, its desync-recovery target back at tick 0 — a real desync before the next matching check then skipped the
  rollback rung.
  - A peer that applies a corrective reset now ignores the remote hashes of the ticks a hash from before the reset
    can be for: on the host, up to the tick before the reset tick or the last tick it had sent its own input for,
    whichever is later; on a guest, up to the tick before the reset tick. Hashes of later ticks are compared as
    before, and the first check tick after the window raises the desync-recovery target.
  - A divergence that begins right after the reset is still reported. When a check tick falls inside the host's
    window, the guest reports it at that tick and the host at the next check tick.
  - The wire format does not change. Our tests reproduce the host's side; a guest ignores a host hash from before
    the reset by the same rule.
- **The first input a guest sends after a corrective reset moved it back is the same on every peer.** A corrective
  reset puts a guest that ran ahead of the host back at the host's tick, while the last tick it sent an input for
  stays where it was. Its next input was placed at that last tick, which already held one. Over an empty input it
  was run by rollback, and a peer that had verified the tick first did not always follow: in our test, with the
  guest's link eight frames or more slow, every peer reported a false desync when that tick was a sync-check tick,
  and a spectator kept the empty input when it was the second tick of a two-tick batch. Over a pressed input it
  was dropped on every peer.
  - That first input now goes to the tick after the last one the guest sent an input for, a tick no peer holds an
    input of that guest for yet. A guest the reset did not move back, and the host, are not affected.
  - The inputs a guest sends before it is past that tick again still go to one tick, as before — now the tick
    after — and the first of them is the one that runs. A guest that sends an input every tick through that
    stretch can get one fewer of them run.
  - The wire format does not change; the change is on the guest's side.

### Tests

- **Reconnect tokens.** Thirty-four new dotnet tests; eleven are written against the API of 0.16.6, and nine of
  them fail on it. On the server-driven server, a request without the named player's token — from a new connection
  with the magic, or with another player's token — is refused as an invalid player for a player who is
  disconnected, past the window, bound to a device, connected or not in the room, and leaves the slot as it was,
  the timeout still removing a player past the window; one naming player 0, with or without a disconnected player,
  is refused and counts nothing. The token a player who left before the match was given does not reconnect the next
  player given its id. A player reconnects with the token it was given at join after an honest reconnect, after a
  lost accept within the session and after a lost full state on a cold start, and its saved credentials keep it; a
  player that joins through `KlothoConnection` gets its token and the service built from the result holds it; a
  late joiner gets its token directly and through `KlothoConnection` and reconnects with it; credentials without a
  token are refused, and the service built from a cold-start result saves the same token. No other player or
  spectator ever receives a player's token, a refused request is logged once and no log line carries a token, a
  reconnect request or `SyncComplete` of the previous layout is not read, and the three messages round-trip the
  token while `ReconnectAccept` keeps its size. On the peer-to-peer host the same request is refused for a
  disconnected guest, for a guest presumed dropped whose connection stays up, and for player 0; a guest's
  in-session reconnect carries its token and keeps it, a guest whose accepted connection dropped unread comes back
  with the same token, a late joiner through `KlothoConnection` reconnects with its token, no guest receives
  another's token, and the token of a guest who left before the match does not reconnect the next guest given its
  id. The existing hand-built reconnect requests, the `SyncComplete` golden bytes and the harness's cold reconnect
  carry the token, and the Brawler test that a reconnect does not run the identity validator now checks it on an
  accepted reconnect.

- **Peer-to-peer roster after a full state, and sync hashes and the first input after a corrective reset.** Thirty
  new dotnet tests; of the twenty-three that drive a session, seventeen fail with the engine and network service
  of 0.16.6. A guest that a corrective reset or a resync carried past a join has the joiner in its roster, also
  after a rollback to the reset tick, and does not desync on the joiner's late inputs, with every peer hashing the
  commands it runs. A reset at or before a join tick the guests had already run takes the joiner out of their
  rosters until the join runs again, and leaves a late joiner in its own. A guest that reconnects within a session
  across a join has the joiner in its roster; across another player's leave it has the leaver out and keeps
  verifying. A reset after a leave keeps the leaver out of every roster, and a state that tracks no participants
  leaves the roster as it is. A guest's hash from before the reset is no desync on the host, for a check tick at,
  after or before the reset tick; a divergence that starts after the reset is reported by the guest at the first
  check tick and by the host at the next; the first check tick after the reset is compared and raises the
  desync-recovery target; and a service that has left the room keeps a hash for those ticks again. The first input
  after a reset that moved a guest back goes to the tick after its last sent one — with a sync-check tick as that
  last tick, where no peer desyncs; with a batch end, where the spectator runs it too; and with a pressed input
  already there, where both run and the inputs after them return to their own ticks — and after a reset that moved
  nobody back it goes to its own tick. An empty input the game sends first stays at the last sent tick and leaves
  the tick after to the first pressed one. Seven tests cover `EcsSimulation`: its participants are none before a
  join, one per slot in slot order, a player that left included, and the same after a full-state round trip; and
  an engine without a network service keeps its roster through a corrective reset or a resync full state that
  holds participants.

## [0.16.6] - 2026-12-03

### Fixed

- **Every peer-to-peer peer keeps verifying after a corrective reset.** When a guest's resyncs fail, a
  peer-to-peer host — on the recovery ladder's third rung — broadcasts its state at its current tick as a
  corrective reset and applies it itself. Every peer, the host included, then cleared its input buffer. Each
  player had already sent its inputs for the ticks from the reset tick up to its input lead, and no peer held
  them any more, so every peer's verified tick stopped for good one tick before the reset, with no error, while
  it kept predicting; no sync hash, failure report or abort followed. A `PlayerJoinCommand` the host held for a
  later join tick was cleared too, and that join never ran.
  - Every peer now keeps the inputs of the reset tick and later and drops only those before it, whose effect the
    state holds. Each input a peer keeps is its own or one the host holds and relays, so the peers keep
    agreeing, and an input already sent for one of those ticks stays the one every peer runs.
  - A late joiner, a reconnected or resynced guest the host is still catching up, and a spectator now get their
    ticks from the reset tick on, starting with the first batch the host sends after the reset. Before this
    build the host no longer held the inputs of the tick it was to send them next, could never build their
    batch, and they stopped as well.
  - The wire format does not change. The host and every guest need this build: with only the host updated, the
    host keeps verifying and the guests stop as before.
- **A peer-to-peer late joiner keeps verifying after a desync recovery.** A late joiner starts from the host's
  full state and runs the ticks it missed in catch-up mode. Its own inputs start at the tick that mode ends,
  while its roster holds it from the full state's tick on. Until its first sync check matched, a desync recovery
  rolled it back to the full state's tick, where it held no input of its own and none would come: its verified
  tick stopped for good, with no error. In our test a late joiner saw such a desync when another guest resynced
  over a link three frames slow, with every peer hashing the commands it runs.
  - A desync recovery now rolls a peer-to-peer late joiner back no earlier than the tick its catch-up mode
    ended; the ticks before it ran on verified inputs only, on top of the full state. A late joiner whose
    catch-up mode ended at the full state's tick — its first batch reached it after its first update — was not
    affected.
  - A game that calls `RequestRollback` on a late joiner with a tick before that one can still stop it.
  - The wire format does not change; the change is on the late joiner's side.

### Tests

- **Peer-to-peer corrective reset and late-joiner rollback.** Twenty-two new dotnet tests; twenty fail on
  0.16.5. After a corrective reset the host and both guests keep verifying with no error: on a plain session,
  where the guest resets its match once and requests no resync; over a link three frames slow; with a guest
  whose input lead is two ticks longer than the host's; with the host, or a guest, three frames behind the
  others; and with inputs that differ from frame to frame, hashed into the state, where no peer desyncs. A join
  pending at the reset is held once by the host and run once by each guest, whose roster is the host's — also
  by a resyncing guest while its catch-up and a late joiner's are still registered — and a spectator keeps up.
  A reset reached through a guest's failed resync, and a second reset reached through failure reports, leave
  every peer verifying. After a reset at an odd tick — the second tick of a two-tick input batch — the first
  batch the host sends starts at the reset tick and no batch fails to serialize, with a spectator and with a
  registered catch-up; after a reset at an even tick it is a whole batch from the reset tick. A late joiner
  that sees a desync before its first sync check rolls back to the tick its catch-up mode ended and keeps
  verifying, and its desync-recovery target is that tick. The rest pin what must not change: a late joiner on a
  slow link ends catch-up mode at its full state's tick, keeps verifying after a rollback there, and its target
  moves on with the first sync check that matches; and a late joiner with no known-good tick is given no
  desync-recovery target when its catch-up mode ends.

## [0.16.5] - 2026-12-03

### Security — a server-driven server takes only reliable commands through `ReliableCommandSubmit`

- **What was wrong.**
  - On `ReliableCommandSubmit` a server-driven server refused only a system command that is not a reliable
    command, such as `PlayerJoin`. A command that is not a system command at all — an `EmptyCommand` or a
    game's slot command — passed, was taken with sequence number 0 and placed on the next tick beside the
    player's own slot input. The server ran both. A client keeps one command per player in a tick's slot, so it
    ran one of them, warned `Command lookup mismatch`, and its state could differ from the server's — in our
    test every client desynced, the sender included. Reported by @Muteless in #19.
  - The sequence number 0 such a command was taken with became the player's last one on the server, so the
    player's first real reliable command, which carries 0, was dropped as a duplicate.
- **What changed.**
  - The server disconnects a client that submits, through `ReliableCommandSubmit`, a command that is not an
    `IReliableCommand` — as it already did for a system command there, and as its per-tick input does for a
    command that belongs on `ReliableCommandSubmit`. An honest client submits nothing else there: `IssueOnce`
    is the only engine path to it.
  - The XML documentation of `IServerDrivenNetworkService.SendReliableCommand` says so.
- **Compatibility.** The wire format does not change, and only the server needs this build. Game code that
  calls `SendReliableCommand` directly with a command that is not an `IReliableCommand` is now disconnected:
  send it through `InputCommand`, or make it an `IReliableCommand` and issue it through `IssueOnce`.

### Fixed

- **A player's reliable commands that share a server-driven tick all run on every client.** A server-driven
  server placed the reliable commands a player submitted between two of its ticks on the next tick, and a
  tick's commands run in ordering-key order — `OrderKey`, then `CommandTypeId`, then player, then
  `SequenceNumber`. A client drops a reliable command whose sequence number is not above the last one it took
  from that player, in that order. So when a later command sorted before an earlier one — by a lower
  `OrderKey` or type id — every client dropped the earlier one, which the server had run: it warned
  `Command lookup mismatch`, and its state could differ from the server's. Two `IssueOnce` calls in one frame
  were enough — in the Brawler sample, placing a building and then using a consumable — and so were commands
  a lost packet held back, commands that arrived while the server stalled, and commands held for a late
  joiner's join tick. Reported by @Muteless in #20.
  - The server now places a player's commands on a tick only while each sorts after the one placed before it.
    The first that would sort before it, and the player's commands after it, wait for the next tick. A
    player's reliable commands therefore run in the order the player issued them, possibly over more than one
    tick: two issued in one frame against their sort order run a tick apart. Other players' commands are not
    held back, and each deferral is logged at debug level. The wire format and the ordering do not change,
    and only the server needs this build.
  - Peer-to-peer gives no such guarantee: a player's reliable commands that share a tick run in ordering-key
    order there.
- **A peer-to-peer late joiner, reconnected or resynced guest, or spectator keeps all of a player's reliable
  commands.** A peer-to-peer host sends a late joiner, a reconnected guest and a resynced guest the ticks they
  missed, and a spectator every tick, as batches that held each tick's commands in ordering-key order. The peer
  drops a reliable command whose sequence number is not above the last one it took from that player, in that
  order. So when two of a player's reliable commands shared a tick and the later sorted before the earlier — by
  a lower `OrderKey` or type id — that peer dropped the earlier one, which the players had run, and its state
  could differ from theirs: a guest desynced, and a spectator, which sends no state hash, diverged without a
  warning.
  - The host now writes each tick's system commands by player and sequence number, and the peer sorts them
    again before running them. The wire format and the order commands run in do not change, and only the host
    needs this build.
- **A peer-to-peer late joiner holds its `PlayerJoinCommand` once.** A peer-to-peer host sends a late joiner's
  `PlayerJoinCommand` to every peer, the late joiner included, and again in the late joiner's catch-up, which
  runs up to the join tick. A late joiner that took both — as when the session is created inside the
  connection's completion callback — held the command twice on its join tick and ran it twice, and so did a
  resynced guest whose catch-up reached another player's join tick, as with a short `LateJoinDelayTicks`. The
  engine's own join handling — the roster, the participant slot and `OnPlayerJoinedWorld` — ran once
  regardless, but a game command system that reacts to `PlayerJoinCommand` ran twice on that peer, and its
  state could differ from the other peers'.
  - A peer now keeps one `PlayerJoinCommand` per joining player on a tick and drops a second. The wire format
    does not change; the change is on the receiving side, so every peer needs this build.
- **A peer-to-peer guest that resyncs or reconnects, and a late joiner, keep verifying.** A peer-to-peer host
  follows a full state with a catch-up: the inputs of the ticks from there on, sent as the host verifies them.
  The catch-up of a resync and of a reconnect ended at the host's own input lead — its tick plus
  `InputDelayTicks` plus its extra delay — and a late joiner's at its join tick. The commands the host had
  already sent out for later ticks were not in it, and the peer did not hold them: a resync clears the guest's
  input buffer, and a reconnecting or late-joining peer was not connected when they went out. The peer's
  verified tick then stopped for good where the catch-up ended, with no error, while the peer kept predicting:
  - after a resync or a reconnect while another player's input lead was longer than the host's — an extra
    delay two ticks above the host's was enough, which is what a late joiner and a reconnected guest are given
    while the host stays at 0 when the round-trip time measures as 0 ms;
  - after a resync or a reconnect within `LateJoinDelayTicks` of a late join, whose pre-join empty input and
    `PlayerJoinCommand` lay past the catch-up. A guest that resynced before the join tick also never ran the
    join, and the new player was missing from its roster;
  - after a late joiner's own resync before its join tick;
  - after a late join into a session whose input lead is longer than `LateJoinDelayTicks` — with the defaults,
    an extra delay of eight ticks or more on every player.
  - The host now sends a resynced guest every command it holds from the full state's tick on, verified or not,
    in one batch right behind the full state, so the guest holds a pending `PlayerJoinCommand` before it runs
    the join tick. A peer whose earlier catch-up is still running gets verified ticks only, through the
    newest tick the host holds a command for.
  - The catch-up of a reconnect and of a late join now runs through the newest tick the host held a command
    for when it served the full state. The join tick does not change.
  - One case stays open. A guest that reconnects before another player's join tick, over a link with a few
    ticks of latency, can predict past the join tick before the catch-up brings the join; it keeps verifying,
    and runs the join only when a desync recovery rolls it back. Before this build that guest stopped verifying.
  - The wire format does not change, and only the host needs this build.

### Tests

- **Each change is under test.** Forty-six new dotnet tests; thirty-seven fail on 0.16.4. End to end, with
  every node hashing the commands it runs: a client that submits an `EmptyCommand` or a slot command through
  `ReliableCommandSubmit` is disconnected while the other client keeps receiving verified ticks, and no client
  desyncs; five pairs of reliable commands whose second sorts before its first all run with no client
  desynced; and two `IssueOnce` calls in one frame — the second sorting before the first by type id, or by
  `OrderKey` — run in the order they were issued, with no client desynced. On the server's collector: a
  command sorting before the one placed waits for the next tick, a later command sorting after it waits with
  it rather than going ahead, the same holds across `OrderKey`s and under a late joiner's placement floor, and
  another player's commands are not held back. The rest pin what must not change: commands that sort in
  sequence order share a tick, and 64 commands of one type share a tick whatever player id they carry.
- **Peer-to-peer catch-up and spectating.** A host's batch writes a player's two reliable commands in sequence
  order when they sort against it, by type id or by `OrderKey`. A resynced guest, a late joiner, a reconnected
  guest and a spectator each keep both commands and run their tick with the host's command list, and the
  resynced and reconnected guests do not desync. A late joiner runs every caught-up tick with the host's command
  list, its join tick and a tick that three players' reliable commands share included.
- **Peer-to-peer join commands.** A buffer keeps one join of a player on a tick, reports the second stored, and
  keeps joins of two players on a tick and of one player on two ticks. A late joiner — joining through the
  message handshake, or built from a connection inside its completion callback or after its poll — and a
  resynced guest whose catch-up reaches another player's join tick each hold that join once and run the join tick
  with the host's command list, and the late joiners built from a connection, hashing the commands they run, do
  not desync.
- **Peer-to-peer full state.** A guest that resyncs keeps verifying with the host when another player's
  input lead, or its own, is two ticks longer than the host's, after another guest reconnected, and after a late
  join; a guest that resyncs before a pending join tick holds the join once, runs it once and has the host's
  roster, on a link without latency and on one three frames slow. A reconnected guest — through the message
  handshake, and rebuilt from a connection inside its completion callback or after its poll — keeps verifying
  past a longer lead, and the guest rebuilt from a connection past a pending join, which it runs once. A late
  joiner keeps verifying when the players' lead reaches past its join tick, and one that resyncs before its
  join tick runs its join once. The rest pin what must not change: the join tick stays `LateJoinDelayTicks`
  ahead, resyncs and reconnects with no longer lead keep verifying, and a peer in catch-up mode that requests a
  full state never verifies a tick the host has not verified.

## [0.16.4] - 2026-12-02

### Security — a peer-to-peer host bounds a guest's commands and takes from a guest only what a guest sends

- **What was wrong.**
  - A peer-to-peer host stored a guest's command for any future tick and relayed it to every other guest. One
    guest could grow the memory of the host and of every other guest without bound — 200,000 far-future
    commands held about 115 MB on each — and the input buffer's per-tick cleanup scanned them all on every
    tick. This is the gap 0.16.2 left open under "Not yet covered".
  - Reliable commands are kept by sequence number, not by slot, so a guest could send any number of them for
    one tick. The host kept and relayed every one, and they would all run on that tick on every peer. A reliable
    command whose sequence number the host had already seen was relayed again each time it came, though every
    peer holding the original dropped it — 1,000 copies of one were relayed 1,000 times.
  - A peer-to-peer host acted on messages only a host sends when a guest sent them. One `SyncComplete` in the
    lobby replaced the host's own player id and shared clock: the host's ready then went to another player, so
    the match never started, and a shifted clock had every guest start early. A guest's
    `RecommendedExtraDelayUpdate` raised the host's input delay by up to `MaxRollbackTicks / 2` ticks until the
    host's next push, and a guest's `SyncRequest` got a reply.
  - A peer-to-peer host took a guest's `SyncHash` and `ResyncFailureReport` for whichever player it named. A
    guest could raise a desync and a rollback in another player's name, move the host's sync anchor to a future
    tick with a hash in the host's name, and leave state behind for any number of made-up players; a peer that
    was not a player, such as a spectator, could push the recovery ladder. Hashes for far-future ticks piled
    up — 200,000 held about 6 MB and took a test tick from 0.02 to 2 ms, since the cleanup scanned them all on
    every tick.
  - A spectator's `FullStateRequest` skipped the per-peer cooldown a player's is under, so the host sent the
    full state for every one.
- **What changed.**
  - A peer-to-peer host drops a guest's command for a tick more than
    `MaxRollbackTicks + MaxRollbackTicks / 2 + InputDelayTicks + FutureInputSlackTicks + LateJoinDelayTicks`
    past its current tick — the window a server-driven server uses since 0.16.2, plus the session's late-join
    delay — without storing or relaying it, and the guest stays connected. Peer-to-peer play has no structural
    bound to rest on: prediction does not stop at a fixed distance from the verified tick, and a guest that is
    sending input does not wait for a stalled host, so it moves one tick further ahead for each tick the host
    misses. A late joiner's first commands are placed on its join tick, which leads the host by the late-join
    delay (less two ticks in our tests). With the defaults the window is 345 ticks, and an honest guest stayed
    within 28 of the host in our tests. The new
    `KlothoNetworkService.FutureInputSlackTicks` (256 by default) covers a command's own extra delay and a
    host stall of several seconds; raise it if a game delays commands by more. The first drop from each guest
    is logged.
  - A peer-to-peer host keeps at most `KlothoNetworkService.MaxReliableCommandsPerTick` (64 by default)
    reliable commands from one guest for one tick, and disconnects a guest that sends past it. Commands from
    several frames can share a tick — while the recommended extra delay comes down, after a command issued with
    an extra delay, or before a late joiner's join tick — so a guest moves a reliable command that finds its
    tick holding that many of its own to the next tick, by its own `MaxReliableCommandsPerTick`; set the same
    value on every peer. With three `IssueOnce` calls a frame while the delay fell from 25 to 0, 14 of 78
    commands ran one tick later. A resync empties a guest's input buffer but not the host's, so a guest also
    counts the reliable commands it has already sent for a tick.
  - The host drops a reliable command whose sequence number it has already seen for that player, without
    relaying it, and the guest stays connected; an honest retry is one.
  - A host that disconnects a guest for a command — a malformed one, one in another player's name, an
    authority-only one, or one past the reliable cap — logs and disconnects once, and ignores the guest's later
    commands until the disconnect arrives. LiteNetLib keeps handing over what it had already received from
    that guest until its next poll — 5,567 of 10,000 commands sent at once in our test — and the host logged
    and disconnected again for each. These warnings end with `— disconnect`.
  - A peer-to-peer host drops the fourteen message types only a host sends — `SyncRequest`, `SyncComplete`,
    `RecommendedExtraDelayUpdate`, `GameStart`, `MatchAbort`, the four roster notifications, `FullState`,
    `ReconnectAccept`, `ReconnectReject`, `LateJoinAccept` and `SpectatorInput` — when a guest sends one, and
    the guest stays connected. An honest guest never sends them.
  - It drops a guest's `SyncHash` or `ResyncFailureReport` that names a player other than the sender's or
    comes from a peer that is not a player, and a `SyncHash` for a tick past the same window as commands; an
    honest guest hashes only verified ticks, well inside it. The first of these drops from each peer is logged.
  - A spectator's `FullStateRequest` is under the same per-peer cooldown as a player's, 2 seconds. A spectator
    asks once, when it is accepted.
  - `KlothoNetworkService.FutureInputSlackTicks`, `MaxReliableCommandsPerTick`, `DefaultFutureInputSlackTicks`
    and `DefaultMaxReliableCommandsPerTick` are new.
  - Not yet covered: a peer that comes back through a cold-start reconnect — a new process — numbers its
    reliable commands from 0 again, while the host remembers the last number it used, so the host drops its
    new ones until the numbers pass that. That needs the next number carried in the reconnect and follows
    separately.

### Fixed

- **A peer-to-peer retry of a reliable command carries its first sequence number.** An `IssueOnce` handle that
  is not resolved within `RetryIntervalTicks` (20) sends again. On the peer-to-peer slot path the retry built
  the command from the factory without setting its sequence number, so it carried whatever number the pooled
  instance last held — commands received from other peers are decoded into pooled instances too. A number
  above the player's last one was stored and run on every peer as a new command, so the command ran twice,
  and it raised that player's last-seen sequence everywhere: the player's next reliable commands were dropped
  on every peer, the sender's own included, until its sequence passed that number. In a test, after another
  guest issued twelve reliable commands, a retry carried 11. A retry now carries the sequence number of the
  first send, as the server-driven resubmit after a resync does.
- **A peer that joined late no longer runs a duplicate reliable command alone.** Its buffer has no last-seen
  sequence for the players already in the match, so a duplicate the host relayed — one the host and the other
  guests dropped — was stored and run only there, and that peer's state diverged. Honest retries were such
  duplicates. The host no longer relays them (see Security), and a peer-to-peer host no longer sends its own
  retries, which a late joiner ran the same way.
- **A peer that resynced no longer runs its own retry alone.** A full state empties the input buffer, and with
  it every player's last-seen sequence. The tracker retries an unresolved `IssueOnce` handle as soon as a
  resync completes, so the resynced peer stored and ran its own retry — a duplicate the host dropped — and
  could diverge again after every resync while the handle stayed unresolved. A peer that applies a full state
  now keeps each player's highest sequence number from before the full-state tick; the commands at that tick
  and after come back through the catchup, as before.
- **A corrective reset no longer runs an unresolved reliable command a second time.** After the host's
  corrective reset, every peer stored the next retry of a command that had run before the reset, so it ran
  twice on every peer. The kept sequence numbers now drop it.

### Tests

- **Each change is under test.** Forty new dotnet tests, thirty of which fail on 0.16.3. A guest's command one
  tick past the window is neither stored nor relayed, 20,000 past it leave the host and the other guest with
  no more ticks than before, a dropped command keeps its sender connected and is counted and logged once, and
  65 reliable commands for one tick disconnect the sender with 64 kept on the host and the other guest. Three
  reliable commands a frame while a guest's delay falls from 25 to 0, or after a command issued 30 ticks
  ahead, keep the guest connected with no tick past the cap; 1,000 copies of one reliable command are stored
  and relayed once; a retry carries the first sequence number even when the pooled instance held a later one,
  and the next reliable command is stored on every peer; and a duplicate is not relayed to a late joiner. A
  guest disconnected for 1,000 reliable commands for one tick or 100 commands in another player's name is
  logged and disconnected once, its later commands are not read until the disconnect arrives, its id is
  guarded again after it, and a command within the late-join delay is kept while one past the window is
  dropped; the drop counters the tests read are there. A late joiner does not store the host's retry, a guest
  that resynced does not store its own retry, a guest whose buffer a resync empties still keeps each tick
  under the cap, and a guest's retry reaches the host and is dropped there as a duplicate while the host's
  first send still reaches the guests. A guest's `SyncComplete` in the lobby, `RecommendedExtraDelayUpdate`
  and `SyncRequest` change nothing on the host, a hash naming another player raises no desync and one naming
  the host leaves the sync anchor where it was, 20,000 hashes past the window leave the host's hash table as
  it was, resync-failure reports naming another player or from a peer that is not a player are dropped, a
  spectator's 100 full-state requests are answered once, and these drops are counted and logged once per
  guest. The rest pin what must not change: a command at the edge of the window is stored and relayed, honest
  guests at the largest recommended delays lose nothing, a forged header with a far-future tick still
  disconnects, 64 reliable commands for one tick are all kept, a reliable command the catchup brings back
  after a full state is kept, every peer's state hash agrees after commands move to the next tick, one
  reliable command a frame keeps its tick, a retry of a command that is not reliable is unchanged, a guest's
  ping, full-state request, own hash and own resync-failure report are handled as before, and a guest still
  applies the host's delay push.

## [0.16.3] - 2026-12-01

### Fixed — the Godot determinism check can be compared with the console baseline again

- Since 0.5.7, `Samples/GodotDeterminismCheck` has not matched `Tools/DeterminismVerification` byte for
  byte, as it says it should. The console tool links the Unity-layout core and the Godot sample the
  addon's single assembly, which also registers Gameplay's components, and since 0.5.7 the state hash
  covers every registered component type, including ones with no instances. Build the console baseline
  with `-p:KlothoCoreLayout=godot` to link the same core as the Godot sample; the two then match again.
  Both tools now print the simulation's layout — types, cleanup types and fingerprint — so a mismatch
  shows before any hash does, and an unknown `KlothoCoreLayout` value fails the build with a message.
  Contributed by @burhanyasar in [#18](https://github.com/xpTURN/Klotho/pull/18).

## [0.16.2] - 2026-12-01

### Security — a ready is the sender's own, and a client's inputs and reliable commands are bounded

- **What was wrong.**
  - Neither a server-driven server nor a peer-to-peer host checked which player a `PlayerReadyMessage` came
    from: it used the `PlayerId` written in the message. A client could ready another player and start the
    match before that player was ready, or un-ready one and hold the start back — and so could a spectator or
    a peer still in the handshake. The forged ready was relayed to every peer, and the setup-fingerprint check
    logged it under the forged id. Reported by @Muteless in #16.
  - A server-driven server rejected an input for a tick it had already run, but kept an input for any future
    tick until that tick came up or the room ended. A client could send inputs for ticks far ahead and grow
    the server's memory without bound — 200,000 of them held about 110 MB. Reported by @Muteless in #17.
  - A peer-to-peer host applied a `GameStartMessage` it received from a guest: one message started the host's
    match and rewrote its session config and roster.
  - A server-driven server queued every reliable command a player submitted, with no limit, and placed them
    only on its next tick — and it runs no tick before the match. A client could submit commands in the lobby
    until the room ended and grow the server's memory, and in a match every command sent between two ticks
    ran in one.
  - A player who left a server-driven room before the match left its pending reliable commands and their
    sequence behind. The next player given the same id inherited both: the leaver's commands ran under the
    new player's id on the first tick, and the new player's own reliable commands — a spawn — were dropped as
    duplicates.
  - Once the match had started, a ready still changed the player's state, was relayed to every peer, and on a
    server-driven server or a peer-to-peer host called `StartGame` again, logging a warning each time. A
    client could flood the logs and the other peers, and flip the host's all-ready state mid-match.
- **What changed.**
  - The authority binds a ready to the player of the peer that sent it, before the fingerprint check, the
    start gate and the relay read it. A ready from a peer bound to no player is dropped. A peer-to-peer guest
    still applies the readies the host relays to it.
  - A ready naming another player in the room is logged as a warning, once per sending peer — in release
    builds too, where debug lines are compiled out. Later ones from that peer stay at debug level, as do a
    ready from a peer bound to no player and one naming no player: an honest client that has no id yet sends
    player 0.
  - A server-driven server drops an input for a tick more than
    `1 + MaxRollbackTicks + MaxRollbackTicks / 2 + InputDelayTicks + FutureInputSlackTicks` past the last
    executed tick. An honest client cannot be that far ahead: it stops predicting `MaxRollbackTicks` past the
    last verified tick, and its recommended extra delay is capped at half of that. The new
    `ServerNetworkService.FutureInputSlackTicks` (256 by default) covers a command's own extra delay — raise
    it if a game delays commands by more; on a `RoomManager` server, set it per room from
    `RoomManagerConfig.OnRoomCreated`, which runs before the room takes peers. A dropped input is not stored,
    not acknowledged and not reported back, because a `PastTick` rejection makes the client add delay. The
    first drop from a peer in each phase is logged, and the phase stats line counts them (`droppedFutureTick`).
  - `ServerInputCollector` gains `SetFutureInputWindow`, a `TryAcceptInput` overload with
    `out bool droppedFuture`, and a `GetAndResetStats` overload that also returns the future-tick count. The
    existing signatures are unchanged, and a collector with no window keeps any future tick as before.
  - A peer-to-peer host ignores a `GameStartMessage` it receives.
  - A server-driven server holds at most `MaxPendingReliableCommands` (64 by default) pending reliable commands
    per player. A peer that sends past it is disconnected and its pending commands are dropped. Nothing is
    refused by phase: a client can reach its start time before the server and submit while the server still
    counts down, and the reliable channel does not resend. Raise the cap if a game issues more reliable
    commands between two server ticks — on a `RoomManager` server, from `RoomManagerConfig.OnRoomCreated`.
  - A player who leaves a server-driven room before the match takes its reliable state with it.
  - Once the match has started, a server-driven server and a peer-to-peer host check a ready's setup
    fingerprints — still the only layout check for a peer joining a running match — and drop it.
  - `ServerNetworkService.MaxPendingReliableCommands` is new. `ServerInputCollector` gains
    `SetReliableInboxLimit`, a `TryAcceptReliable` overload with `out bool overflow`, and `ClearReliableState`.
    The existing signatures are unchanged, and a collector with no limit keeps any number of pending commands
    as before.
  - Not yet covered: a peer-to-peer host still stores and relays a guest's far-future commands. That needs a
    bound of its own and follows separately.

### Tests

- **Each change is under test.** Forty-one new dotnet tests, twenty-three of which fail on 0.16.1. On the
  server-driven server: a forged ready, a forged un-ready, a ready from a peer bound to no player, the relay
  naming the sender, the fingerprint log naming the sender, the one warning per forging peer, a ready naming
  player 0 or no player counting as the sender's, a reliable-command flood in the lobby and in a match, a
  leaver's reliable state reaching the next player with its id, and a ready after the match started. On the
  peer-to-peer host: a forged ready, a ready from a peer bound to no player, the relay naming the sender, a
  guest's `GameStartMessage`, the one warning per forging guest, and a ready after the match started. For
  future inputs: one tick past the window, 20,000 past it, and the acknowledgement of a dropped input alone
  and in a bundle. The rest pin what must not change: a guest applies the readies the host relays, a client
  driven to its prediction limit with the largest delays still has its input kept, honest inputs every tick
  through a delay push are never dropped, the collector's window, bootstrap start, silence and counters, a
  ready from a peer bound to no player leaves no warning, setting `FutureInputSlackTicks` resizes the window
  and counts a negative value as 0, a different layout is still refused after the match started, a player's
  reliable commands up to the cap all run, a reliable command reaching the server during its countdown is
  kept, and the collector's reliable limit and state clearing. Three existing ready tests now give their peer
  a player.

## [0.16.1] - 2026-11-28

### Changed

- The `HFSMRoot` registry may be written while other threads read it. `Register` and `Clear` publish a new
  registry instead of changing the one readers hold, so `Has` and `Get` never miss a root that was
  registered before them — a reader on another thread could fail to find one, or get `ArgumentException`
  ("Unknown HFSMRoot"), while a root was being registered. Reads cost the same; each registration now
  allocates the registry anew, so register when building graphs, not per tick.

### Fixed

- Brawler sample: every simulation in a process ran its bots on one shared HFSM root, whose decisions and
  actions were built once from the first simulation's data assets. On a dedicated server, whose rooms tick
  in parallel, two rooms whose bots used a skill at the same time could swap the skill command — the
  skill action filled one command object for every room — so a bot cast with another room's player id
  and aim, and that room's server state diverged from its clients'. Rooms created later also used the first
  room's bot assets. `BotHFSMRoot.Build` is replaced by `BotHFSMRoot.Create`, which builds a new isolated
  root on each call; `BotFSMSystem` builds one per simulation (`BotFSMSystem.Root`) and drives its bots
  with it, and `BrawlerSimSetup` spawns bots with that root. Bot behavior and the state hash are unchanged.

### Tests

- **Each change is under test.** The `HFSMRoot` registry has three new dotnet tests. Two fail on 0.16.0:
  registering or clearing leaves the registry a reader already holds unchanged, and readers on other
  threads find every root registered before they started while another thread registers — a race test,
  which failed on 0.16.0 each time it was run. The third pins the field the editor's HFSM window reads, by
  name and type. The Brawler bot fix has three new EditMode tests and one server scenario. Two of the
  EditMode tests fail on 0.16.0: two simulations built with different bot assets each decide with their
  own, and the bots of two simulations using a skill at the same moment — forced with a barrier — each send
  their own player id. The third checks that every simulation's root has the same shape and that the HFSM
  window still finds one. The server scenario spawns bots the way a match does and checks that each comes
  up with a running HFSM; it passes on 0.16.0 and holds the spawn path.
- **The Brawler dedicated-server suite no longer fails or logs errors at random.** Its mock transport kept
  what rooms sent in an unguarded dictionary, and rooms that tick in parallel wrote it at once, so a room
  could throw while answering a handshake; the room caught it, so it showed only in the log. The mock now
  keeps its state under a lock — the real transport is safe to call from several rooms at once. A straggler
  test counted a room twice in about 2% of runs: it took the rooms to be slow on the loop's first cycle, but
  the first update after `Engine.Start` drops its delta and does not tick. The test now spends that update
  before the loop starts. The two tests that tick rooms in parallel now also fail when a room logs an error,
  which their "no crash" checks could not see. New checks cover the mock under concurrent calls and the
  first loop cycle ticking.
- **Verified.** Each guard was checked to fail when the rule it guards is undone (twelve mutations). A match
  with three bots that use their skills gives the same state hash and full-state fingerprint as 0.16.0 at
  four ticks, in Debug and Release. The dotnet suites pass in Debug and Release, the Brawler server suite
  passes, the EditMode suites pass on Unity 6000.3.28f1 and 6000.6.8f1 (the 2022.3 line was not run), and
  the Godot samples, built against the rebuilt addon, play a headless match over a real UDP transport — a
  dedicated server with two server-driven clients, and a peer-to-peer host with a guest.

## [0.16.0] - 2026-11-28

### Changed — each simulation owns its component layout, so rooms in one process may differ

- **What was limiting.** The component heap layout — `maxEntities`, the per-component maxCount overrides
  and the reservation-prune set — was one process-wide value, fixed by the first simulation built.
  - A dedicated server could not give two rooms different values: the second room was refused and its
    peer got `RoomNotFound`.
  - A client process that joined a second match with different values threw while building that
    match's simulation in a release build.
  - In editor, debug and test builds the second simulation recomputed the shared layout under the first
    one instead. The first simulation's components then read as absent and its state hash changed, or
    every access threw `ArgumentOutOfRangeException` (reproduced with 128 → 64 and 64 → 128 entities).
- **What changed.** `EcsSimulation` computes an immutable `FrameLayout` from its own inputs when it is
  built, and shares it with its live frame and its rollback ring (`EcsSimulation.Layout`, `Frame.Layout`).
  Building a simulation changes no process-wide state, so simulations with different inputs run side by
  side, and `RoomManager` no longer refuses a room whose inputs differ from another room's. A room's players
  still receive its values in `SimulationConfigMessage` and its spectators in `SpectatorAcceptMessage`, and
  the Ready exchange still compares the layout fingerprint. For the same inputs the layout, its fingerprint
  and the state hash are unchanged.
- **Breaking.**
  - `ComponentStorageRegistry.TypeIdCache<T>.Layout` is removed. `Frame.GetStorage<T>` reads the frame's
    own layout.
  - The static layout readers on `ComponentStorageRegistry` (`GetLayout`, `LayoutFingerprint`,
    `LayoutTypeCount`, `CleanupTypeCount`, `GetHeapSize`) describe only the default layout set explicitly
    with `EnsureLayoutComputed` — for single-simulation tools such as a memory report or a replay verifier.
    Building a simulation no longer sets it. Without one, `GetLayout` throws and the fingerprint and counts
    read 0. Code that reads them for a running simulation should read `frame.Layout` or
    `EcsSimulation.Layout`.
  - The static `EcsSimulation.ComponentTypeIdAt(int)` reads the same default layout, so without one it returns
    -1 for every index. The type id at a position of a running simulation's layout comes from the instance
    `GetComponentTypeIdAt(int)`.
  - `new Frame(maxEntities, …)` and `new FrameRingBuffer(capacity, maxEntities, …)` no longer fix a
    layout. They use the default layout when its `maxEntities` matches, otherwise a layout from
    `maxEntities` alone (no overrides, no pruning). A frame that must match a simulation comes from
    `EcsSimulation.CreateCompatibleFrame()`. `Frame.CopyFrom` throws on a frame of another layout instead
    of copying bytes into offsets that mean something else.
  - Brawler sample: `PlatformerCommandSystem.BuildingSlotCapacity` takes the simulation's `FrameLayout`,
    and so does `NavMeshEffectiveTickSystem`'s constructor.
- **Cost.** A component access reads the frame's layout instead of a per-type static, one more load. In a
  dotnet benchmark (200 entities, two systems that touch components per entity) the system phase of a tick
  took 3.4% longer and the tick with its state hash 2.6% longer; the rollback snapshot is unchanged.
- Contributed by @CHUNG-HAO-CHIA in [#15](https://github.com/xpTURN/Klotho/pull/15).

### Changed — LiteNetLib 2.1.5

- Updated LiteNetLib to [2.1.5](https://github.com/RevenantX/LiteNetLib/releases/tag/2.1.5): vendored as
  source under `Runtime/ThirdParty/LiteNetLib.v2.1.5/` on Unity (byte-identical to the tag's sources), and the
  NuGet package `LiteNetLib 2.1.5` on Godot. The release adds `ReadOnlySpan<byte>` overloads of `Reject`,
  `DisconnectPeer`, `DisconnectAll` and `Disconnect` (the `byte[]` ones remain and forward to them),
  bounds-checks the `NetDataReader` peek methods, fixes `NetDataReader` reads on ARMv7 Android, adds macOS
  support to the native socket and returns 0 from `GetPacketsCountInReliableQueue` when there are no
  channels. Klotho's transport calls only the overloads that remain, so nothing changes on its side.

### Added

- **`FrameLayout`** (`MaxEntities`, `HeapSize`, `LayoutFingerprint`, `RegisteredTypeIdsSorted`, `GetLayout`,
  `HasLayout`), `ComponentStorageRegistry.ComputeLayout(maxEntities, maxCountOverrides,
  prunedComponentTypeIds)`, `Frame(FrameLayout, …)`, `Frame.Layout` / `Frame.HeapSize`,
  `EcsSimulation.Layout` / `CreateCompatibleFrame()` / `GetComponentTypeIdAt(int)` and
  `FrameRingBuffer(int, FrameLayout, …)`.
- **Isolated HFSM roots.** `HFSMBuilder.BuildIsolated()` validates and assembles a graph without
  registering it in the process-wide `HFSMRoot` registry, and `HFSMManager.Init` / `Update` / `Deinit` take
  the root itself. `Update` and `Deinit` throw when the root passed has a different id from the one the
  entity was initialized with. Contributed by @CHUNG-HAO-CHIA in [#15](https://github.com/xpTURN/Klotho/pull/15).

### Fixed

- A spectator built its simulation without the room's maxCount overrides and reservation-prune set, because
  `SpectatorAcceptMessage` did not carry them. Spectating a room that pruned or capped a component — the
  Brawler dedicated server always prunes — ended at the first relayed `PlayerReady` with
  `AbortReason.LayoutMismatch`. The message now carries both, appended after its existing fields
  (`MaxCountOverrideTypeIds`, `MaxCountOverrideValues`, `PrunedComponentTypeIds`). Servers, hosts and
  spectators must run matching builds: a spectator of this build that joins an older one drops the shorter
  accept as malformed and waits until its cancellation token or a disconnect ends the attempt. Games that
  isolate builds by transport connection key should bump it.
- Replay playback built its simulation without the recording's maxCount overrides and reservation-prune
  set: `IReplayMetadata.ToSimulationConfig()` left them out. A replay of a match that pruned or capped a
  component — every Brawler match prunes — played under another layout, so its tick-0 hash did not match
  `InitialStateHash` and nothing louder than an Information line said so. `ToSimulationConfig()` now
  restores both, and playback logs a warning when its layout fingerprint still differs from the recorded
  one. Code that took that config to play a replay under its own layout now gets the recorded one; to play
  under another, change the two inputs on the returned config before passing it on.
- Brawler sample: the replay verifier fixed the process default layout from each file's inputs, so in a
  release build the second file of a `--verify` batch with different layout inputs came back unverifiable
  (`layoutFrozenDifferently`). It now computes each file's expected layout fingerprint from that file's
  inputs, and the verdict `layoutFrozenDifferently` no longer exists; a batch may mix layouts. A file whose
  recorded fingerprint differs is still `anchors=mismatch:layout`.
- `Frame.TryGetReflectableStorage` returned a view for a reservation-pruned type, reading offsets 0 at
  the head of the heap. It now returns false, as for an unregistered type. Only the editor's entity
  component window uses it.
- `RoomManager` kept a disposed or shut-down room in its slot until the slot was reused, which held the
  room's simulation heaps (frame × rollback ring) alive. The slot is now released. Contributed by
  @CHUNG-HAO-CHIA in [#15](https://github.com/xpTURN/Klotho/pull/15).

### Tests

- **Each change is under test.** There are 21 new dotnet tests, and fourteen assertions in three Brawler
  server scenarios. Six of the dotnet tests fail on 0.15.1: a second simulation with different layout inputs
  is built and keeps its own layout (three cases), a simulation built in recompute mode leaves a live one
  intact (two cases), and a pruned type has no reflectable storage. The server scenario that asserted the
  refusal of a room with a different `MaxEntities` now asserts that both rooms run; the other two cover the
  released room slot and the building storage bound read from each room's layout. The rest cover the new
  API — the legacy `Frame(int)` constructor as a function of `maxEntities` and the default layout alone
  (with recompute on and off), `CopyFrom` across layouts, the engine's fingerprint, the memory report, the
  cleanup pass, positional type ids and isolated HFSM roots.
- **Verified.** Each guard was checked to fail when the rule it guards is undone (thirteen mutations). For
  the same inputs, the layout fingerprint, the state hash and the full-state bytes are identical to 0.15.1
  in Debug and Release. The dotnet suites pass in Debug and Release, the Brawler server suite passes, the
  EditMode suites pass on Unity 6000.3.28f1 and 6000.6.8f1 (the 2022.3 line was not run), and the Godot
  samples build against the rebuilt addon.
- **Tooling.** `Tools/run-all-tests.sh` now also runs Brawler's LiteNetLib integration tests — host and three
  clients over real UDP on loopback: handshake, countdown, commands, ping and disconnect. That test assembly
  targets every platform, so the Unity Test Runner files it under PlayMode and the EditMode run had never
  picked it up. It is a separate PlayMode run limited to that assembly (`brawler-playmode` in the summary,
  `--no-playmode` to skip).

## [0.15.1] - 2026-10-31

### Security — the authority no longer takes a command on the word of the peer that sent it

- **What was wrong.** A follow-up review of 0.15.0 found that the receive paths trusted what a command said
  about itself, and accepted any kind of command.
  - A server-driven server kept the player id and tick written inside a client's command payload. A client
    could name another player, steering that player's character, or another tick, which the server ignored
    but every client filed the command under — sending all of them into a desync and a full-state resync.
  - A peer-to-peer host stored and relayed a guest's command without checking that it came from the player
    it named. A guest could send commands as the host or as another guest, get past the host's seal on an
    input slot it had already closed, or send from a peer bound to no player at all.
  - Nothing checked a command's kind. `PlayerJoinCommand`, which only the authority creates, was accepted
    from any client. In peer-to-peer, one such command from a guest put a player who does not exist into
    every node's roster, and every node's verified tick stopped for good, waiting for that player's input
    (reproduced; nobody was disconnected). In server-driven mode it added the ghost participant on the
    server and every client, and could overwrite the join entitlement a replay plays back.
  - A server-driven client could send a reliable command (`IReliableCommand`) in its per-tick input
    instead of `ReliableCommandSubmit`, skipping the server's in-match entitlement gate and its sequence
    dedup.
  - A command payload shorter than its 4-byte type, or of a type the receiver does not register, was
    dropped silently by the server-driven server, and a peer-to-peer host relayed an unknown type to every
    guest — while a payload that failed to decode disconnected its sender.
- **What changed.**
  - The server-driven server stamps its input slot's player id and tick over the payload's.
  - The peer-to-peer host disconnects a guest whose command header names a player other than the guest's
    own, whose payload disagrees with its header, or that is bound to no player.
  - The authority disconnects the sender of a framework system command — an `ISystemCommand` that is not
    an `IReliableCommand`, today only `PlayerJoinCommand` — on every receive path. The server-driven
    per-tick input path (`ClientInput`, `ClientInputBundle`) also refuses reliable commands; they come
    through `ReliableCommandSubmit`. A guest's reliable commands on the peer-to-peer slot path are
    unaffected.
  - A payload that yields no command — too short, of an unknown type, or failing to decode — disconnects
    its sender on the authority; a guest still logs and drops it. The warning says which, and for a failed
    decode names the exception type and message.
- **Compatibility.** The wire format does not change, and peers of the same build never send what is now
  refused — every honest send path was checked. What behaves differently is that a peer that does is
  disconnected rather than ignored. That includes a client built with command types the receiver does not
  register (a build mismatch), game code on a server-driven client that sends a reliable command through
  `InputCommand` instead of `IssueOnce`, and a client that sends a game-defined `ISystemCommand` that is not
  an `IReliableCommand`.

### Fixed

- **Replays.** A replay whose tick table points outside its command stream is refused on load
  (`InvalidDataException`) instead of failing during playback. The Brawler sample's `--verify` reports a
  playback that throws as verdict 20 (`playbackFailed=<type>:<message>`) instead of ending the process on
  an unhandled exception (exit 134 on macOS) and leaving the rest of the batch unverified.
- `CommandFactory.DeserializeCommands` returns the commands it already decoded to the pool when a later
  one in the array fails.
- `ClientInputBundle` refuses a negative entry length, and the four zero-copy messages check their length
  the same way whether they are read from an array or a span (latent — no receive path reads them from a
  span).
- `DataAssetReader`'s collection loaders check the entry count against the bytes left before sizing the
  list. A corrupt count in a local file throws `InvalidDataException` instead of allocating for it first
  (381 MiB for one 12-byte file).

### Added

- **`TryDeserializeCommandRaw(…, out ICommand command, out Exception error)`** — the same decode as the
  three-argument form, which is unchanged, that also hands back what the decode threw (null when it did
  not).

### Tests

- **Each fix is under test.** There are 53 new dotnet tests, and one more scenario in the Brawler server
  suite (a replay whose playback throws). Five of them run a server-driven server and two real clients end
  to end, through the handshake: a forged join or a reliable command sent as per-tick input disconnects its
  sender and never reaches the other client, while an honest reliable command still runs and still passes
  through the entitlement gate. 41 of the 53 fail on 0.15.0. The other twelve are controls that must hold
  either way — an honest command is still accepted, a guest's or client's reliable command still goes
  through, a zero-length bundle entry still decodes, data assets still round-trip — or exercise the new
  overload. The reflection test that keeps the count-bomb list complete now selects members by the
  generator's own rule (fields and properties, any accessibility, `[KlothoOrder]` without `[KlothoIgnore]`).
- **Verified.** Each guard was checked to fail when the rule it guards is undone, with one known gap: a
  single-type data asset collection cannot be built to sit exactly at the bound, so that loader's bound is
  held only by a round trip. The dotnet suites pass in Debug and Release with no failures, the EditMode
  suites pass on Unity 2022.3.62f3, 6000.3.27f2 and 6000.6.7f1 with the package recompiled, and the Godot
  samples, built against the rebuilt addon, play a headless match over a real UDP transport — a dedicated
  server with two server-driven clients, and a peer-to-peer host with a guest.

## [0.15.0] - 2026-10-25

### Security — a malformed or hostile payload can no longer make a peer allocate, read stale bytes, or throw past the serializer

- **What was wrong.** Lengths and counts read from the wire were trusted.
  - A `ClientInput`, `ReliableCommandSubmit`, `Command` or `VerifiedState` message whose length field
    claimed more bytes than were sent was accepted, and its command bytes were read from whatever the pooled
    receive buffer still held — an earlier packet's bytes, possibly another peer's. A negative length was
    accepted too and threw later, in the handler.
  - A collection count was allocated before anything was read: a 9-byte `ClientInputBundle` made the
    server allocate 762 MiB, a 13-byte `GameStart` 190 MiB. That held before authentication as well — the
    serializer picks the type from the first byte whatever the sender's role, and `RoomRouter` decoded any
    type before checking for a handshake. A replay did the same with its stream size (a 213-byte file,
    953 MiB) on the server-side `--verify` path, which exists to read replays clients submit.
  - A command that failed to decode inside a well-formed message threw out of the handler: the server kept
    the sender connected and lost the pooled command, and a peer-to-peer host relayed it to every guest
    first, each of which threw in turn.
- **What changed.**
  - `SpanReader.Skip` refuses to move past the end. The four zero-copy messages skip their command bytes
    through it, so a short message is malformed and `MessageSerializer.Deserialize` returns null — the
    server or host disconnects the sender, as for any malformed message.
  - A generated `Deserialize` checks every collection count against the bytes left before it allocates:
    each element writes at least a known number of bytes (its size, or the 4-byte length prefix of a
    `string`), so a count that cannot fit throws `InvalidDataException`. `ClientInputBundle` and the replay
    stream size are checked the same way by hand.
  - Before authentication only first-message types are deserialized: `RoomHandshake` at the router,
    `PlayerJoin` / `ReconnectRequest` / `SpectatorJoin` at the server and the peer-to-peer host.
  - A command that fails to decode goes back to the pool and its sender is disconnected by the authority;
    a guest logs and drops it. The peer-to-peer host decodes before it relays, so a malformed command is no
    longer relayed. An unknown command type is handled as before.
  - The zero-copy messages read the right bytes when the message does not start at index 0 of its buffer
    (latent — no caller did that with these messages).
  - What a hand-written codec that reads another machine's bytes has to do — check a length or count
    against the bytes left before allocating for it, and assign every member on every read — is in
    [Serialization.md §10](Docs/Serialization.md#10-manual-serialization-escape-hatch).
- **Compatibility.** The wire format does not change, and bytes a writer produced always pass: every
  registered message round-trips empty and filled. The generated code calls no new runtime API, so a newer
  analyzer over an older `xpTURN.Klotho.Runtime.dll` still compiles. What behaves differently: a negative
  collection count, which a `List` field used to read as empty, is now refused, and a hand-written codec
  whose `Skip` runs past the end now throws instead of leaving the reader past it.

### Added

- **`CommandFactoryExtensions.TryDeserializeCommandRaw`** — decodes a raw command without throwing. False
  when the payload is malformed, true with a null command when its type is unknown. `ICommandFactory` is
  unchanged.
- **`SpanReader.SourceOffset`** — the offset the byte-array constructor was given, for indexing into
  `SourceBuffer`.

### Tests

- **Hostile payloads are under test.** New dotnet tests send each shape above — a length past the end, a
  negative length, a count bomb on every collection field of the engine messages (a reflection test keeps
  that list complete), a truncated command on every authority path, a non-handshake first message, a
  replay with a forged stream size — and check that it is refused without allocating, that the sender is
  disconnected, and that the decoded command goes back to the pool.
- **Verified.** On the previous runtime and analyzer, 50 of the 56 new tests fail; the other six pin what
  must hold either way — no false reject across every registered message, the normal path allocates
  nothing, the count-bomb list is complete, and the peer-to-peer host's early exits return their command
  — and each was checked to fail when the rule it guards is undone. Compiling one of the checks out of
  release builds was caught only by the Release run, so the dotnet suites ran in both: they pass in Debug
  and Release with no failures, the EditMode suites pass on Unity 2022.3.62f3, 6000.3.9f1 and 6000.6.0f1 with the package
  recompiled, and the Godot samples build against the rebuilt addon.

## [0.14.3] - 2026-10-23

### Fixed — a null or uninitialized collection field no longer breaks the generated codec

- **What was wrong.** In `[KlothoSerializable]` types and data assets, a collection field (`T[]`,
  `List<T>`, `Dictionary<K,V>`) that was null made the generated codec throw `NullReferenceException` —
  in `GetSerializedSize` for most element types, in `Serialize` for `string` elements. A `List` or
  `Dictionary` field without an initializer threw on read even when the sender had filled it, because the
  generated `Deserialize` starts by clearing it. In server-driven mode the throw came after the command was
  already in the local input buffer, so the client predicted an input the server never received.
- **What changed.** A null collection is now written as empty and reads back as an empty instance — the
  same direction as `string`. On read, a null `List`/`Dictionary` is created at the read count and an
  existing one is cleared and reused, so a pooled command still allocates only on its first read;
  `readonly` fields and get-only properties are refilled in place. A zero-length array reads back as
  `Array.Empty<T>()`. `Serialize` allocates nothing, null or filled. The rules for all three kinds —
  `string`, `byte[]` and collections — are now in
  [Serialization.md §6](Docs/Serialization.md#6-supported-field-types).
- **Compatibility.** The wire format does not change: count 0 was already how an empty collection was
  encoded, and filled collections serialize byte for byte as before (pinned for a command, a data asset and
  three engine messages). The generated code calls no new runtime API, so a newer analyzer over an older
  `xpTURN.Klotho.Runtime.dll` still compiles. What you cannot do any more is tell null from empty on the
  receiving side; if a command needs "absent", give it a `bool`.

### Added — KLSG008: a collection field without an initializer

- **What it says.** A collection field with no declaration initializer (`= new List<int>()`,
  `= System.Array.Empty<int>()`) gets a warning. The codec turns its null into an empty collection, so a
  null the game meant as "absent" is lost, and a server-driven client predicts with a null that the server
  and its own verified resimulation never see. Data assets are included: one registered straight from JSON
  (`LoadFromJsonAndRegister`) never passes through the codec, so a field the JSON leaves out stays null.
  Not reported for a type that writes its own `SerializeData`/`GetSerializedSize`, nor for `string` and
  `byte[]` fields.
- **If your build treats warnings as errors**, an existing collection field without an initializer now
  fails it. Add the initializer, or `#pragma warning disable KLSG008`. All 18 collection fields in this
  repository already had one.
- **The warning does not withhold the codec.** The serializable analyzer used to generate a type only when
  it had no diagnostics at all; it now stops only on errors. It reported nothing but errors before, so no
  existing type is affected.

### Tests

- **The shipped analyzer DLL is now under test, not just the generator source.** New dotnet tests declare
  their own commands and data assets, so their codecs come from
  `com.xpturn.klotho/Plugins/Analyzers/KlothoGenerator.dll`; a DLL that was not rebuilt after a generator
  change fails them. They cover the null and uninitialized cases above, the wire goldens, and the
  `string[]` / `List<string>` size term the generator gained in 0.5.0 — prompted by
  [xhocquet/Klotho#3](https://github.com/xhocquet/Klotho/issues/3), where a project's copy of the DLL
  predated it.
- **Verified.** Of the tests for the null handling, 8 of 14 runtime tests and 3 of 7 generator tests fail
  on the previous analyzer and pass on this one. The rest pin what must hold either way: the five wire
  goldens were taken from the previous analyzer; the round trip of `readonly` and get-only members, like the
  codec surviving the warning, was checked to fail when the rule it guards is undone; and four generator
  cases cover where KLSG008 must stay silent. The dotnet suites pass in Debug and Release with no failures,
  the EditMode suites pass on Unity 2022.3.62f3, 6000.3.9f1 and 6000.6.0f1 with the package recompiled and
  no KLSG008, and the Godot samples build against the rebuilt addon.

## [0.14.2] - 2026-10-22

### Fixed — frames handed to view code can read data assets

- **What was wrong.** `VerifiedFrame`, `PredictedPreviousFrame` and `TryGetFrameAtTick` hand out
  ring-buffer slots, and `PreviousUpdatePredictedFrame` a copy taken at the start of the previous
  update — not the live frame. Those frames are created without an asset registry and filled by
  `Frame.CopyFrom`, which copied the state but not the registry. On them `GetAsset` threw
  `KeyNotFoundException` (`DataAsset not found`) and `TryGetAsset` returned `false`, while the same call
  on `PredictedFrame` succeeded. A view factory or `OnActivate` that looked up, say, a character's stats
  on the verified frame failed. Klotho's own view code and the samples read assets only from the live
  frame, which is why nothing caught it.
- **What changed.** `Frame.CopyFrom` now carries the registry along with the state, so every copy
  resolves exactly the assets the live frame does. The registry is shared, not duplicated: the copy
  still allocates nothing, and the registry is not part of the state hash or of any snapshot, so
  determinism and the wire format are unchanged. A rollback hands the live frame back the registry it
  was saved with, which is the one it already had. Prototypes are still not copied — snapshot frames
  are for reading, and `CreateEntity(prototypeId)` belongs on the live frame.
- **Compatibility.** One behaviour change, for code that calls `Frame.CopyFrom` itself: the target now
  takes the source's registry. Copying *into* the live frame from a frame you built without a registry
  would now leave the live frame with that empty one, so copy into it only from a frame that was
  filled from it — as the engine's rollback does — or pass the registry when you construct the frame.
- **Attribution.** The fix was contributed as
  [`xhocquet/Klotho@0411a61b`](https://github.com/xhocquet/Klotho/commit/0411a61b3de1e08adac2f41b55f125cb80bfa754)
  (both repositories are Apache-2.0). The corrected source comment and the regression tests are ours.
- **Verified.** The new `FrameAssetRegistryCopyTests` fail on 0.14.1 (two of three; the third pins the
  rollback case above) and pass with the fix. The dotnet runtime suite passes in Debug and Release with
  no failures, and the Godot samples build against the rebuilt addon.

## [0.14.1] - 2026-09-17

### Added — HFSM states can carry display names, and the HFSM window no longer depends on the Brawler sample

- **What was wrong.** The Unity HFSM window found state names by searching every loaded assembly for the
  type `Brawler.BotStateId` and reading its integer constants. Outside the Brawler sample it found
  nothing, so every other project saw bare state ids; with more than one HFSM root it put Brawler's names
  on all of them; and on Unity 6000.6 the assembly scan raised UAC0005.
- **What changed.** Name a state where you declare it: `.State(Idle).Named(nameof(Idle))`. The name is
  stored on the graph as `HFSMStateNode.Name`, and the window reads it from the root it is showing. A root
  without names still shows ids, now with a one-line hint. Names are display only — the runtime never
  reads them and they are not part of any snapshot or hash — so an overlay on Godot or a server can print
  them too (`HFSMRoot.Get(rootId).States[id].Name`), no reflection involved.
- **Compatibility.** Additive: existing graphs build unchanged and unnamed states behave as before.
  `Named` may be called once per state and rejects a blank name; two states in one root sharing a name is
  an advisory (a warning, or a throw under `Build(strict: true)`). The Brawler bot graph names its five
  states.

### Fixed — the package builds on Unity 6000.6 without errors or analyzer warnings

- **What broke.** Unity 6000.6 marks `Object.GetInstanceID()` obsolete *as an error* and makes
  `EntityId` 64-bit with no integer conversion, so the view pool (keyed by prefab instance id), the
  static-collider exporter (a `HashSet<int>` of seen objects) and six diagnostic log lines stopped
  compiling. Unity 6000.4 and 6000.5 already print the deprecation.
- **What changed.** The pool and the exporter key by the prefab / GameObject reference itself
  (`Object.Equals` / `GetHashCode` compare the same id the int did, on every supported editor), and the
  log lines go through a new `UnityObjectId.Of(Object)` helper that returns the raw `EntityId` on
  6000.4+ and the instance id before that. No behaviour change: pools hit and miss exactly as before,
  and on 2022.3 / 6000.0 / 6000.3 the logged ids are byte-for-byte what they were. The pool also lost a
  dictionary that was written but never read.
- **`DEVELOPMENT_BUILD` is gone from every guard.** Unity 6000.6 flags the symbol (UAC0009) and 6.8
  removes it — the analyzer reads `#if` lines even inside an inactive `#else`, so a version check cannot
  hide it. Every development player also defines `DEBUG` (measured on 2022.3, 6000.3 and all four
  6000.6 managed code variants) and every Klotho guard already had a `DEBUG` term, so nothing changes
  inside Unity. The one guard without that term, the P2P sample's dev identity, now reads
  `UNITY_EDITOR || DEBUG`.
- **Outside Unity, add `DEBUG` where you added `DEVELOPMENT_BUILD`.** In Godot that only matters for
  `ExportRelease`; `Debug` and `ExportDebug` already define it. For a .NET server's core diagnostics,
  build with `-c Debug` rather than `-p:DefineConstants=…`, which replaces `DEBUG`, `TRACE` and your
  project's own defines. Either way `DEBUG` also turns on the core's debug-only checks.
- **No UAC0005 warnings from the package.** Unity 6000.6 also warns that `AppDomain.GetAssemblies()` can
  return assemblies a domain reload already unloaded. Klotho calls it in two places: to run the source
  generator's registrations and to resolve data-asset types in JSON. The 6000.6 editor still runs on
  Mono, where the call returns exactly what `CurrentAssemblies.GetLoadedAssemblies()` does, in the same
  order, before and after a script reload (measured). Both calls sit in assemblies that reference no
  engine code and cannot call that API, so they suppress the warning at the call, which clears it from
  editor and player builds. This will be revisited when the Unity editor moves to CoreCLR.
- **`meshData` is marked `[NonSerialized]`.** Unity 6000.6 also warns (UAC1001) that the `meshData`
  field of `FPPhysicsBody` and `FPStaticCollider` is skipped by serialization, because `FPMeshData` is
  not `[Serializable]`. Unity never serialized it, and it should not: `FPMeshData` computes its bounds
  and content hash in `SetData`, which Unity's field-by-field loading would skip. Both fields now say
  so, which clears the warning. Klotho's binary format, the collider JSON sidecar and the source
  generator ignore the attribute. **One visible change:** Json.NET honours `[NonSerialized]`, so if you
  serialize these structs with Json.NET, `meshData` is no longer written.
- **Verified.** The EditMode suites pass on Unity 2022.3.62f3, 6000.3.9f1 and 6000.6.0f1, and the 6000.6
  run recompiles the package without UAC0009, UAC0005 or UAC1001. New EditMode tests on 2022.3 and
  6000.6 cover the prefab-keyed view pool and `UnityObjectId`. The P2P sample compiles on 6000.3, the
  Godot samples build against the rebuilt addon, and the dotnet suites pass with no failures.
- **Tooling.** The 6000.6 project `Samples/Unity6000.6.Tests` joins `Tools/run-all-tests.sh` as a third
  editor gate (`--no-unity-6000-6` to skip, `UNITY_6000_6_PATH` to point at another install). The runner
  also reports when the 2022.3 and 6000.6 copies of the smoke tests drift apart; the report never fails
  the run. CI now fails if `DEVELOPMENT_BUILD` or `UNITY_64` comes back, in C# sources or in the
  committed Godot addon DLLs.

## [0.14.0] - 2026-09-09

### Changed — a hop is costed boundary to boundary, so a long route no longer drifts off the straight line

- **What it is.** 0.13.0 added planning in legs: instead of one huge search to a far destination, the
  walkable surface is cut into **nodes**, a route through those nodes is picked first, and the real
  A\* solves only the next leg. That route was costed from the *centre* of one node to the centre of
  the next, and that is where a leftover detour came from — a path running at an angle to the grid
  walked 6–10% further than the straight line, however far it went.

  A hop is now costed from **the boundary a unit enters a node by to the boundary it leaves by** —
  think of them as the doorways of a room. It is the straight distance between the two when the way
  across is clear, and the length of the way *around* when something is in between. And the node a
  route enters is chosen by the best estimate of the whole remaining trip *through* it, rather than
  by whichever boundary is nearest.

- **What you get.** Measured on the same routes: the middle of a route is now **1.000× its straight
  line at cell 16 and 1.002× at cell 32**, at every distance — it was 1.06–1.10×. A 27° route across
  a 48-cell test field went from 1.062× to **0.997×**. Ground that is expensive to cross (a band of
  swamp) is charged to the node it actually lies in instead of to its neighbour. Where a route turns
  a corner of the grid, a unit is now aimed past **both** crossings it is already standing next to,
  instead of finishing a leg on the tick it was planned. Nothing is allocated per tick.

  The route search itself is **faster on open ground** (a 96×96 test field: 44 → 30 µs per search —
  boundary costs make its estimate tighter) and **slower on cluttered ground** (the Field sample:
  29 → 40 µs — costing the way around walls makes it look at about 25% more nodes). An 800-unit
  order tick on the open field is unchanged: 47.2 → 45.8 ms.

- **What it costs to build.** Building the graph now also builds the table of boundary-to-boundary
  costs, and on a cluttered mesh that is most of the work: the 22k-triangle Field at cell 16 went
  from 13 ms to **~45 ms** (cell 32: 10 → 41 ms, measured with tiered compilation off). It was
  ~80 ms when the table first landed, and three things brought it down without changing a single
  value. The way-around search — 80% of the Field's boundary pairs have a wall on the straight line
  between them — reads a small per-triangle table instead of taking a square root at every step, and
  stops as soon as it has the boundary it was asked about. The straight-line check decides with exact
  integer comparisons and divides only where it has a real candidate. And the automatic install
  measures a cell size before committing to it, so it never builds the table for one it is about to
  reject. Between them, the Field's boot — which tries two cell sizes and keeps the second — went
  from ~207 ms to **~50 ms**.

  A static mesh pays this once, at boot. A game that re-bakes at runtime pays it per re-bake, off the
  tick — and from the second re-bake of a match on, the graph being prepared **copies the rows of
  every node the re-bake left alone** from the graph it is replacing. (A node's costs depend on its
  own cell and the eight around it, and one building changes one cell.) On the Field's re-baked
  meshes that is **10.8 ms per re-bake instead of 43.6 at cell 32** (cell 16: 7.7 instead of 52.2;
  eight buildings at once: 15.2) — bit for bit the same graph a plain build gives, with nothing
  allocated once it is running. The first re-bake after boot still builds whole, because the graph it
  would have copied from was made from the asset's own triangulation, plus about 3 ms spent finding
  that out. The table itself is small: 288 KB for the Field at cell 16. On open ground the way-around
  search never runs at all, and what a build costs there is the straight-line checks along its border
  nodes (the 96×96 field: 50 ms at cell 16).

- **Compatibility.** These costs fold into the navigation fingerprint, so **a 0.13.x replay of a game
  that planned in legs is refused** by this version, exactly as a changed mesh would be, and a 0.13.x
  client and a 0.14 client refuse each other before the match starts. (0.13.1 changed nothing on this
  side, so both 0.13 releases sit together here.) Games with no graph at all —
  every mesh inside the A\* budget, or `autoInstallAbstractGraph: false` — are unchanged bit for bit.
  **No public API was removed or renamed.**

### Fixed — a graph you install yourself could be quietly replaced by the one before it

- **What went wrong.** The engine can prepare the graph for a coming mesh swap ahead of time, off the
  tick. If your game installed its own graph with `SetAbstractGraph` *after* that had already
  happened, the prepared one was left in place — and the next swap adopted it, silently putting the
  **previous cell size** back. From then on, a machine that had prepared and a machine that had not
  were planning on two different graphs. A swap happens mid-match, which is after the fingerprint
  check players pass when they join, so nothing caught it: the two simply drifted apart. Installing a
  graph now discards anything prepared for the one it replaces.

- **Brawler sample.** The replay file path is resolved in `Awake` rather than in a field initialiser,
  so it no longer asks Unity for a user-data path before Unity is ready to answer.

### Added — diagnostics: what the automatic install did, and what a mesh is not telling you

- **`FPNavAgentSystem.DebugLadderProbes` and `DebugLadderPairTablesBuilt`.** The automatic install
  tries cell sizes from the top down until one fits. The first counts how many it tried, the second
  how many it actually built out — at most one per install. The gap between them is the work the boot
  no longer does.

- **Ground that costs less than plain distance is now reported.** Route estimates assume no triangle
  is *cheaper* to cross than the distance across it. Nothing stops a mesh from carrying one — a road
  at half cost is natural to author — and where one exists the estimate stops being conservative, so
  a first hop may not be the best one. The build now says so once, with a count, instead of staying
  quiet about it.

- **A mesh whose triangles disagree about who their neighbours are is reported, not fatal.** Meshes
  Klotho builds cannot be like this; a hand-made or third-party one can, and nothing checks it on
  load. Such a pair is now skipped with an error naming how many were found, rather than stopping the
  mesh swap it turned up in.

- **A swap says why it could not reuse the graph it had.** When the prepared graph cannot hand over
  its rows — a different cell size, or a mesh that has already been recycled — the swap log now names
  the reason, instead of only reporting the cases that worked.

## [0.13.1] - 2026-09-09

### Fixed — transport teardown: the manager field is no longer handled outside the lock that guards it

- **Two threads could tear down the same `LiteNetManager` at once.** `LiteNetManager.Stop()` is
  check-then-act (`if (!_isRunning) return;`) with no internal lock, and `CloseSocket()` walks
  `_isRunning = false` → `Join()` → `_receiveThread = null` unguarded, so a second caller entering
  while the first is mid-teardown either returns early — reporting success over a teardown still in
  flight — or NREs at `_receiveThread.Join()` or `_logicThread.Join()` as the first caller nulls the
  field between the check and the call. The window is not an instant: `_isRunning` is cleared inside
  `CloseSocket()`, *after* the loop that shuts down every peer, so it scales with the connected peer
  count. `LiteNetLibTransport` now serializes teardown on its own lock and takes ownership by
  capture-then-null, so exactly one caller drives `Stop()` to completion and a concurrent or repeat
  `Disconnect()` is a no-op. `Stop()` itself runs outside the lock — it joins the receive and logic
  threads, which must not be done while holding it. Contributed by @StephenLujan in
  [#10](https://github.com/xpTURN/Klotho/pull/10).

- **Hosting a second session in one process failed to bind the port.** `Listen()` overwrote
  `_netManager` without stopping the manager already in it. That is reachable, not theoretical:
  `KlothoSessionFlow.StartHostAndListen` is a per-session entry point and `KlothoSessionDriver`
  keeps one transport alive across sessions by design, so hosting again arrived with the first
  manager still running. The abandoned manager kept its receive and logic threads and its bound
  socket with nothing left referencing it, and the new `Start(port)` then contended with a port the
  old socket still owned — observed as `Address already in use` on every subsequent attempt, with no
  recovery short of restarting the application. `Listen()` now stops the previous manager and clears
  its dead peer registrations before binding.

- **`Connect()` published the manager before starting it,** then re-read the field three times
  instead of holding a local. A concurrent `Disconnect()` landing before one of those reads threw a
  `NullReferenceException`; landing after the read that feeds `Start()`, it took the reference, found
  `_isRunning` still false, no-opped, and nulled the field — leaving a running manager with two
  threads and a bound socket that nothing referenced and nothing could ever stop, one pair per
  reconnect attempt. Building and starting the replacement now happen under the same lock, and the
  local drives the rest.

- **`OnConnectionRequest` read the manager field without a guard.** It is the only listener callback
  that touches it, and callbacks dispatch on whichever thread called `PollEvents()`, so a
  `Disconnect()` from another thread could null it mid-dispatch — for the whole of `Stop()`'s joins.
  It now captures once and rejects the request when the manager is gone: the request object carries
  its own manager reference, so the check decides the max-connections verdict only, and accepting
  would have built a peer on a manager being discarded.

  No raw dereference of the field remains — every use is null-conditional, inside the lock, or
  through a local.

### Fixed — `ServerLoop`: a shutdown that takes its time is no longer force-exited, and an embedded loop no longer owns the process

- **The hard-timeout watchdog fired unconditionally,** so a shutdown that overran
  `SHUTDOWN_TIMEOUT_MS` (3000 ms) was force-exited with **exit code 1 while proceeding normally** —
  a normal stop reported as a failure to systemd, Kubernetes or CI. The overrun is structural rather
  than exceptional: phase 2 waits per straggler room, serially, at `SHUTDOWN_PHASE2_TIMEOUT_MS`
  (1000 ms) each, so three outstanding rooms consume the entire budget before `ShutdownAllRooms()`,
  the flush wait and `Disconnect()`'s thread join even start. The watchdog is now cancellable and is
  released when shutdown completes. Contributed by @StephenLujan in
  [#11](https://github.com/xpTURN/Klotho/pull/11).

- **`new ServerLoop(..., ownsProcess: false)` for a loop embedded in a host application.** A
  dedicated server owns its process and may hook `Console.CancelKeyPress` / `AppDomain.ProcessExit`
  and force-exit; a loop running on a background thread inside a client or host app must do neither.
  Both were unconditional, so a normal session shutdown force-exited the whole host — and the hook
  half was worse than it sounds: the Ctrl-C handler sets `e.Cancel = true`, so an embedded loop did
  not merely observe the host's Ctrl-C, it **swallowed** it, leaving the process up with only the
  server loop stopped. Defaults to `true`, so every existing dedicated-server caller is unchanged.

  Two obligations come with `false`, both documented on the parameter: the host must call `Stop()`
  itself, since neither signal is hooked — exiting without it leaves rooms unshut — and a wedged
  shutdown is no longer cut loose, so the thread running `Run()` can block indefinitely rather than
  force-exiting.

- **The watchdog is released on every exit path, not just the clean one.** Its cancellation was the
  last statement in `GracefulShutdown()`, so a throw from any phase skipped it: the watchdog stayed
  armed, force-exited three seconds later and logged a hard timeout — burying the exception that
  actually ended the shutdown behind a timeout that never happened. The phases now run under
  `try`/`finally`.

## [0.13.0] - 2026-09-08

### Added — planning in legs, so a long move order stops failing; and a partial path when a search still runs out. Both on by default

- **What it is.** On a big map, one A\* search from a unit to a far destination is expensive and can
  give up before it finds anything. Planning in legs cuts the walkable surface into **nodes**, picks
  a route through those nodes first, and then asks the real A\* for **only the next leg** — the hop
  to the next boundary. Each search stays small no matter how far away the destination is.

- **What it buys, measured.** 800 agents on a 96×96-cell field, all ordered across the map at once:

  | | before | after |
  | --- | --- | --- |
  | the tick that takes the order | 1001.7 ms | **38.0 ms** |
  | units that got no path at all | 358 of 800 | **0** |
  | searches that hit the A\* budget | 3,226 | **0** |
  | paths clipped by the corridor buffer | 4,774 | **0** |

  The two caps stopped binding rather than being raised: a leg never leaves its node, so it cannot
  outgrow either one.

- **What it costs: a slightly longer walk.** A node-by-node route is not the shortest one. A unit
  crossing the field walks **1.10× the straight-line distance at worst**, and **1.01×** on a long
  crossing — the detour is roughly constant, so it matters less the further you go. Units do not
  stall or circle when they change legs.

  Two rules keep that number small. The route is priced from the unit's **actual position** and the
  **actual destination** at the two ends, instead of from the centres of the nodes they stand in;
  and a leg **aims along the boundary segment** at the point that makes the crossing straightest,
  rather than at its midpoint. Two more rules govern how a unit behaves at a boundary rather than
  how far it walks: a leg is sent on to the **next** crossing when it is handed the one just made
  (reaching a boundary leaves the unit on the near side of it), and a leg hands off at the unit's
  turning radius `v² / a` rather than at the tight arrival threshold used for a destination — no
  steering can hold a tighter arc, so asking a unit to pass within centimetres of a boundary it must
  turn at makes it orbit that point.

- **The engine turns it on itself, and the cell size is chosen for you.** `FPNavAgentSystem`'s
  constructor looks at the mesh it is built on and, when a flat search can run out of budget on it
  (`triangles > FPNavTuning.MaxIterations`), derives an abstract graph before the first tick and
  before Ready compares fingerprints. `FPNavTuning.AutoInstallAbstractGraph` is the switch, on by
  default. It asks only about budget exhaustion: a corridor clamped by the cap is walked and
  re-planned, not failed, and asking about that too would have put a graph on every mesh past 128
  triangles. A mesh within the budget gets nothing — every shipped Brawler stage.

  Node width depends on cell size *and* on how finely the mesh is triangulated, and that density
  varies **tenfold** across the shipped assets, so no fixed number is safe everywhere. The
  constructor starts at `GridCellSize × 16` and halves until the widest node fits the corridor cap,
  taking the first size that does. Deriving is *cheaper* at larger cells (8.5 ms at cell 64 against
  40.8 ms at cell 4 on the 22k-triangle asset), so it tries the cheap sizes first — on that asset it
  settles in two attempts at cell 32, 81 nodes, in about 20 ms (Release). A mesh no cell size fits
  is left flat with a warning.

  The same ladder is public as `FPNavAgentSystem.TryInstallAbstractGraphIfBeneficial`, for a game
  that turned the automatic install off and wants to decide later, or wants the either-condition
  contract (budget *or* cap; `exhaustionOnly` selects the constructor's). It never throws — it runs
  on your initialization path, where an exception is a failed boot — and every outcome is a value
  **and** a log line, including the ones where it decides to do nothing. A game that wires its own
  graph (cell size, cost fold or mask) turns the automatic one off in the tuning, or simply installs
  over it — `SetAbstractGraph` replaces, and says once what it discarded.

  `MaxIterations` is thereby two things: the search budget and the legs threshold. Lowering it turns
  legs on for more meshes; raising it to 65536 turns automatic legs off for a 22k-triangle stage
  without saying so. There is deliberately no separate threshold: the budget is the exact condition
  under which a flat search can fail, and a second number would drift from it.

- **Off is exact, and the fingerprint says which side you are on.** With
  `autoInstallAbstractGraph: false` and no graph installed, the agent system plans exactly the flat
  path it always did, bit for bit — that is how the two are compared on one fixture. Install one and
  where units walk changes, so the graph's checksum folds into `GetNavFingerprint`: on `Field` the
  constructor moves the fingerprint to the value the explicit helper produced before, which proves
  the two build the same graph. A mesh small enough not to need legs is left alone and its
  fingerprint does not move.

  The same fingerprint catches peers that disagree — legs on against legs off, or two different cell
  sizes — at the Ready exchange, before a match can diverge. Agents whose area mask is not the one
  the graph was built for quietly keep the flat path (the graph would otherwise promise them
  crossings that mask forbids); `DebugMaskFallbackCount` counts them.

- **A rebaking game pays nothing extra on the tick.** If your game rebakes the navmesh at runtime,
  every swap has to rebuild the graph — 10.2 ms on the 22k-triangle asset, inside the very tick that
  sliced rebaking works to keep short. It no longer happens there. The engine builds the graph on
  the frame *before* the swap, from the mesh the rebake driver is already holding, and the swap just
  adopts it.

  **You write nothing.** Register a navigation system that implements `INavGraphPreparer` —
  `FPNavAgentSystem` does — and the same frame heartbeat that paces rebake slices does this too.
  Missing it would be invisible (nothing breaks; a tick merely costs more), which is exactly why it
  is not left to a game to remember. A preparation is adopted only when it was built for that exact
  mesh **and** the mesh's contents still match, so a pooled and rewritten mesh can never be paired
  with a stale graph. When it does not land — the driver served the mesh from its cache, or rebuilt
  it synchronously — the swap rebuilds as before, and warns once, pointing at
  `PrepareAbstractGraphFor` for a game that swaps meshes by a path of its own.
  `FPNavMeshRebakeDriver.PeekPreparedMesh` is the read that makes it possible, and it moves nothing.

- **Numbers you can read to see whether any of this is working.** All are peer-local, outside the
  state hash, and never reset.

  | on `FPNavAgentSystem` | what it tells you |
  | --- | --- |
  | `DebugExhaustedWithoutLegsCount` | searches that ran out of A\* budget **with nothing shortening them**. Not the same as "no graph installed": a graph can be present and still not shorten a particular search, and those are the ones most easily missed. One warning per system accompanies it, and names why there is no graph — the switch is off, or no cell size fit |
  | `DebugLegEndedOnPlanTickCount` | legs that ended on the very tick they were planned, meaning the unit never travelled. Read as a rate against `DebugLegAdvanceCount`: near zero is healthy, climbing together means the turning radius `v² / a` has grown wider than a node and the unit re-plans every tick. A warning says so once, with both numbers |
  | `DebugGraphRederiveCount` | swaps that rebuilt the graph on the tick. Zero for a game with no graph — which is why this cost went unnoticed |
  | `DebugGraphPreparedAdoptedCount` / `DebugGraphPreparedMissedCount` | swaps that took a prepared graph, against swaps where one existed but did not fit |
  | `DebugMaskFallbackCount` · `DebugAbstractSearchFailedCount` · `DebugLegAdvanceCount` | mask fallbacks, node routes that do not exist, and legs completed |

  `FPNavMeshPathfinder.DebugLastSearchIterations` reports what the most recent `FindPath` **call**
  spent, and **0 when that call did not search at all** (an endpoint off the mesh, a blocked or
  masked endpoint, start and goal in one triangle). It belongs to a call, not to an agent: one
  pathfinder serves every agent in a tick.

- **Both editor visualizers show it.** Loading a mesh that either cap can bind on gets a notice
  saying which one, worded as *can* rather than *will*. The graph the constructor installed is shown
  and marked *automatic*; you can also derive one at a chosen cell size and cost fold, see its node
  and edge counts and its checksum, draw the node partition over the mesh, and watch legs replan as
  units move. Clearing it, or loading with the *auto legs* switch off, is how you look at legs
  **off** — which is how the plan-tick failure above was found.

- **The public surface is deliberately small.** `FPNavAbstractGraph` is a handle: build it, hand it
  to `SetAbstractGraph`, read it back from `FPNavAgentSystem.AbstractGraph`, and read `NodeCount`,
  `EdgeCount`, `MaxNodeDiameter`, `MaxLegCorridorTriangles`, `NodeComponentCount` and `Checksum` to
  tune it. One accessor is public, `NodeOf(triangleIndex)` — which node claims a triangle, `-1` when
  none does — and that is the whole partition, since an edge between nodes is exactly "two
  neighbouring triangles in different nodes". The tools draw the partition from that one call. Edge
  **costs** stay internal: publishing a cost would invite a second copy of a formula that can drift.

  Two of those numbers are easy to confuse, so they are named apart. `MaxNodeDiameter` counts
  **hops** across the widest node; `MaxLegCorridorTriangles` counts **triangles**, which is what the
  corridor cap counts, and is the one to compare against `FPNavTuning.CorridorCap`.
  `SetAbstractGraph` refuses a graph built from a different mesh, and one whose widest node cannot
  fit the corridor — that refusal is what turns "a leg fits" from a measurement into a guarantee.

  See [`Navigation.md` § Planning in legs](Docs/Navigation.md#planning-in-legs) and
  [`Navigation.Rebake.md`](Docs/Navigation.Rebake.md) for the rebake side.

- **When a search still runs out of budget, it hands back a partial path.** A mesh whose nodes never
  fit the corridor cap, or a game that turned legs off, still has searches that exhaust
  `MaxIterations` — and until now those returned nothing: the unit sat at `PathFailed` until the game
  gave it a new order. With `FPNavTuning.PartialPathOnExhaustion`, on by default, such a search
  returns the corridor to the **closest point it reached**, the unit walks it, and plans again from
  the end — the way Detour and Unity's NavMesh answer the same situation.
  `new FPNavTuning(partialPathOnExhaustion: false)` is the pre-0.13 answer, bit for bit: the off
  fingerprints and a corridor golden over `Field` are pinned alongside the default ones.

  Measured on the shipped `Field` mesh (22k triangles) with legs off, 256 orders, 105 of which
  exhaust the default budget: **93 of 105 arrive**, median one hop, no cycles. On a serpentine every
  clipped corridor end lies *further* from the goal than the hop began, and the unit still arrives —
  progress is judged at the closest node, not at the point walked to.

  What it costs, and what a game should look at: each hop is a full-budget search (bounded per hop by
  the fixes below, but a long order is now several searches rather than one), and the new way to fail
  is *after moving* — a pocket that faces the goal looks like progress, the unit walks in, and fails
  there, so any code that treats `PathFailed` as "the unit did not move" wants a look (Brawler's bot
  fallback is gated on standing inside a building and is unaffected). A partial is only given when it
  brings the unit closer by more than its own hand-off radius (`v² / a`), so a re-plan never starts
  where the last one did. The switch joins the navigation fingerprint as its own term (zero when
  off), so peers that disagree are refused at Ready, FullState and replay load.
  `FPNavPathFailure.Diagnose` given a pathfinder now tells `NoRoute` from `BudgetExhausted`; both
  visualizers label a partial Find Path result; `DebugPartialPathCount`,
  `DebugPartialRejectedCount` and `DebugPartialHandoffCount` count partials given, refused for no
  progress, and walked to their end.

- **The failure diagnosis is split into its two halves, and the editor simulators search on a
  pathfinder of their own.** `FPNavPathFailure.DiagnoseEndpoints` is the cheap half (footing,
  endpoint, swap marker) and `FPNavPathFailure.SearchVerdict` the expensive one (the re-search that
  tells `NoRoute` from `BudgetExhausted`); `Diagnose` is the two composed. Handing `Diagnose` the
  pathfinder the agent system runs on — the very instance it says must never be given — re-runs a
  full-budget search on the engine's stack at every repaint of a `PathFailed` agent and pushes its
  *budget exhausted* counter up with no agent involved. Both simulators search once per failure on a
  separate pathfinder built with the engine's tuning and remember the verdict, re-asking only the
  endpoint half each repaint. Removing an agent slides its budget attribution and verdict down with
  it.

- **A clipped partial corridor ends at its farthest point from the unit, not at the cap.** The best
  node can never sit inside the unit's reach radius (its progress is at least that radius, and
  progress cannot exceed distance), but the corridor cap cuts at a triangle count, and on a
  switchback that cut landed straight across the wall from the unit — inside the radius at full
  speed. The hand-off then fired on the tick the plan was made, cleared the repath cooldown, and the
  next tick planned again: a full-budget search per tick until the unit's own motion carried the end
  away. Measured on a 28-cell serpentine at speed 7, 62 such plans in bursts of up to 17 ticks
  (96 hand-offs where 31 suffice); on a 96-cell one at speed 9, 191 hand-offs against 71 at speed 7.
  A clipped chain is cut at the kept prefix's farthest triangle — a valid prefix, minus exactly the
  part that doubled back, which on a switchback is the turn — and both fixtures drop to 31 and 88
  hand-offs with no plan-tick hand-off at all. Unclipped partials, the progress rule and the goldens
  are unchanged; off stays bit-identical. `DebugPartialEndedOnPlanTickCount` on the agent system
  counts the event, exact without a graph like the hand-off counter.

- **A goal already in the open set when the budget runs out comes back as a whole path (with partial
  paths on), and the exhaustion warning says what the unit actually got.** The budget can run out in
  the window between the push that discovers the goal and the pop that would finish — about ten pops
  on the shipped `Field` asset, one on a switchback, and never once in 1,045 exhausted searches there,
  so this is rare. In that window the best-node rule would hand back a partial to the triangle
  *beside* the goal (the goal's heuristic is measured at its entry edge, and a neighbour's edge
  midpoint is usually nearer the goal point), and the unit would spend one more hop and one more
  full-budget search to finish. The chain behind a queued goal is a real path, so it is handed back
  whole; the exhaustion stays counted. With the switch off the answer is still `false` — that search
  failed before too, and a path there would move the frame hash without a revision bump. The
  once-per-system warning has three outcomes instead of two: reading the pathfinder's last-call flag
  described only the second of two searches, and said "no path" when a flat retry after an exhausted
  leg search — or this recovery — had produced a whole one.

- **The editors draw a partial path to where it actually ends, and the play-mode overlay reconstructs
  routes with the game's tuning.** A Find Path that funnels a partial corridor toward the goal draws a
  polyline from the corridor's last triangle straight across ground the search never reached — the
  funnel appends its end point as the last portal unconditionally — under a label saying the path
  stops short. Both visualizers call the eight-argument `FindPath` and funnel toward its `partialEnd`,
  the same point the agents steer at. The Unity scene overlay that redraws a live agent's route in
  play mode takes the tuning off the game's query instead of building a default-tuned pathfinder over
  it, so a game with a different budget sees its own corridor rather than a default one — or the "no
  path" straight line the default budget produced. `DebugLastPathWasPartial` on the pathfinder says
  whether the last call was clipped short; the partial end is the overload's `partialEnd`.

- **The editors' failure sentence follows the exact per-agent verdict, and the re-search asks for
  the engine's minimum progress.** A failure has two attributions: the re-search's (`NoRoute` or
  `BudgetExhausted`, exact per agent, with or without a graph) and the tick-wide one (`FailureKind`,
  exact only without a graph). The sentence is keyed on the verdict first, so the prescription —
  *planning in legs makes each search local, which is what removes this* — appears exactly when the
  exact verdict says the budget ran out, and the tick-wide attribution is the fallback for the cases
  the re-search cannot answer. `FPNavPathFailure.Describe(BudgetExhausted)` is mode-neutral — *the
  search budget ran out before it could decide* — because whether partial paths were on is the
  caller's to know; the editors add that clause themselves from their agent system's tuning.
  `Diagnose` and `SearchVerdict` have overloads taking the agent system's `WaypointThreshold`, so a
  system that changed it (and whose agent's `Speed² / Acceleration` is below it) gets a re-search that
  refuses the same partial the engine refused, instead of accepting it and answering "cannot be
  explained". The last search that fails an agent is always the flat one to its destination — a
  failed leg search falls back to it — so the re-search's target is already right.

- **Both NavMesh visualizers load a mesh with their own tuning.** Three inputs next to Load —
  `Search Budget` (`FPNavTuning.MaxIterations`, minimum 1), `partial paths`
  (`PartialPathOnExhaustion`) and `auto legs` (`AutoInstallAbstractGraph`) — feed
  `LoadFromBytes(bytes, tuning)`, and the simulator, its diagnosis pathfinder and the load-time
  exhaustion warning pick the tuning up from there. Without them no shipped stage could be made to
  exhaust a search, so the PARTIAL labelling, the partial-path drawing and the budget diagnosis were
  unreachable in the editor; and since a lowered budget is exactly what turns the automatic graph on,
  the third switch is what lets an exhaustion be shown at all. Applying is reloading: the query,
  pathfinder, funnel and agent system hold the tuning they were built with and the agent system
  refuses a trio that disagrees, so the section says when the input differs from what is loaded and
  offers the reload, which clears agents, placements and the leg graph like any load. The corridor
  cap is deliberately not a knob — the agent component's corridor buffer is sized to it at compile
  time.

### Changed — the default navigation fingerprint moves, and the crowd-scaling guidance says what spreading the load cannot do

- **Every game that never named a tuning has its navigation fingerprint move, and that is a
  deliberate compatibility break.** Two defaults are new: `PartialPathOnExhaustion` is its own term
  of the fingerprint, so the default stack's fingerprint moves by exactly that term on every mesh;
  `AutoInstallAbstractGraph` folds the graph's checksum in on a mesh past the budget (`Field`, not any
  shipped Brawler stage). Replays recorded before 0.13 are refused by a 0.13 build, and a 0.13 peer
  and a 0.12 peer refuse each other at Ready and on FullState. That refusal is the protection
  working; keeping the fingerprint still would have let an off peer and an on peer meet and diverge
  silently. The two breaks ship in one release on purpose — one break, not two — and a game that
  wants its 0.12 replays must name **both** switches off: `new FPNavTuning(partialPathOnExhaustion:
  false, autoInstallAbstractGraph: false)`, or the replays are refused by the graph instead. The four
  pinned fingerprints and the corridor goldens in the test suite carry both values, so the off state
  stays proven identical to the old one. Both editors' tuning input defaults to on as well.

- **[`Navigation.md` § Crowd Scaling](Docs/Navigation.md#crowd-scaling)** described two levers — a
  bounded admission queue, and splitting the agent array into clusters — without saying what they
  cannot do. Both **spread** work; neither makes a search cheaper. So neither helps the ~42% of
  searches that run out of A\* budget and come back with no path: spread over ten ticks, those
  become ten ticks of failures instead of one. The queue also does not fit a 10 Hz tick — by the
  last admission tick the units admitted earlier are already moving, so the steady-state cost runs
  alongside it (~113 ms against a 100 ms budget, before any game logic).

- **Raising `MaxIterations` is now called out as the wrong direction**, which matters because
  `FPNavTuning` made it reachable. The searches that exhaust the budget are the expensive ones, so a
  bigger budget turns fast failures into slow successes and raises the total. A long order on a big
  map needs a cheaper *kind* of search — which is what planning in legs is; and since 0.13 a bigger
  budget also turns automatic legs off.

## [0.12.1] - 2026-09-06

### Added

- **Navigation caps are now per instance — `FPNavTuning`.** Ten limits that used to be
  compile-time constants are values on a new struct: `MaxAgents`, `CollisionResolveIterations`,
  `BfsFrontierCap` (graph-local obstacle query), `MaxIterations` (the A\* budget), `MaxPortals` /
  `MaxWaypoints` (the funnel that turns a triangle corridor into corner points), `MaxNeighbors` /
  `MaxOrcaLines` (avoidance, with the obstacle budget derived as the difference), `MoveMaxQueue`
  (surface walk) and `CorridorCap`. Pass one as the **optional** last constructor argument to
  `FPNavMeshQuery`, `FPNavMeshPathfinder`, `FPNavMeshFunnel`, `FPNavAvoidance` or
  `FPNavAgentSystem`; omit it and nothing changes, because the defaults are the values that shipped
  before. Read `Tuning` on any of them to see what a given instance actually runs with.

  **A tuning is build identity, not a preference.** Every cap can change where an agent ends up, so
  all lockstep peers must build navigation with the same tuning and a replay must be played back
  with the tuning it recorded. Two guards enforce that: `FPNavAgentSystem` compares the tuning of
  everything handed to it — the constructor, `SetAvoidance`, and the four-argument `SwapNavMesh` —
  and throws, naming the collaborator and the first cap that differs; and the navigation
  fingerprint folds the tuning in, so two differently tuned peers are caught at the Ready exchange
  before the match starts (see below). `FPNavTuning` compares by value (`Equals`, `==`, `!=`), and
  `Validate()` throws instead of clamping when a value cannot work: every cap must be positive,
  `MaxNeighbors` must leave room for obstacle lines, and `CorridorCap` must fit the fixed corridor
  storage in `NavAgentComponent`.

  Two caps behave differently from the rest. The funnel **truncates** rather than failing when a
  path needs more portals or waypoints than it has room for — it clamps to its own buffers — so
  those two caps trade path detail for memory. And `CorridorCap` buys copy and replan behaviour,
  not reservation: the corridor buffer inside `NavAgentComponent` is a fixed compile-time size, so
  lowering the cap does not shrink the frame heap.

  `NavCorridorHelper.SetCorridor` now returns how many corridor triangles it had to drop, and
  `FPNavAgentSystem` accumulates that into `DebugCorridorCopyTruncatedCount`. Under one consistent
  tuning the copy cannot truncate, so **0 is the only correct value**; anything else means the
  search and the component storage were built from different caps.

- **Queries that only answer with ground the agent may actually use.** `FPNavMeshQuery` gained
  `FindPassableTriangle`, `FindPassableTriangleForEndpoint`, `ClosestPassablePoint` and
  `ProjectToPassable`. `FindPath` and `MoveAlongSurface` have always honoured `isBlocked` and
  `areaMask`; the "nearest point on the navmesh" lookups did not, and since retained footprints
  arrived in 0.12.0 that gap is easy to hit — a footprint is *on* the mesh, so an unfiltered lookup
  hands it back as a perfectly good answer and the caller commits to a destination its own
  `FindPath` will refuse. The new members take an `areaMask` and skip blocked or out-of-mask
  ground.

  **The four existing unfiltered members are unchanged, deliberately** — that is why these are new
  names rather than a new parameter. Three engine callers need the unfiltered answer: `FindPath`
  (it resolves the endpoints first and then attributes a block/mask refusal to
  `DebugBlockedEndpointCount` / `DebugAreaMaskRejectedCount`, which would collapse into "off-mesh"
  otherwise), the post-swap agent reseed (an agent standing on forbidden ground still needs a valid
  triangle to escape from), and `ClosestPointOnNavMesh`'s own first step.

  `ProjectToPassable` has one failure mode the unfiltered projection does not: if the nearest
  *passable* point is beyond `maxDist` while impassable ground lies inside it, the call fails
  rather than returning a point the caller cannot use. Code that treats failure as "stop" will stop
  more often near buildings; `maxDist` is the knob.

  **Hash-neutral** — purely additive, no existing path changed.

- **`FPNavMeshQuery.FindTriangleForEndpoint` — the endpoint rule the engine itself uses.** Public,
  so a tool can resolve a destination exactly the way `FindPath` does. Its tie-break is described
  under *Fixed*.

- **`FPNavPathFailure` — a name for why an agent is not moving.**
  `Diagnose(in nav, query, mesh, failurePredatesSwap)` re-walks `FindPath`'s guard chain, read-only,
  and returns an `FPNavPathFailureReason`; `Describe` turns it into the short label a tool prints.
  Both editor visualizers use it, so Unity and Godot report the same wording. It is public runtime
  API rather than `internal` because the Godot adapter ships as source and compiles into whatever
  assembly the consuming project happens to be — there is no assembly list to grant access to.

- **The navigation fingerprint now answers "same mesh, same pathfinding, same caps".**
  `FPNavAgentSystem.GetNavFingerprint()` folds a behaviour revision and the tuning digest alongside
  the mesh content. Peers on builds that plan different paths, or that are tuned differently, now
  differ at the Ready exchange — which already compares this value in both P2P and server-driven
  modes — instead of desyncing mid-match with nothing pointing at navigation. Nothing new goes over
  the wire, and `0` still means "no navigation registered", so a peer without navigation is never
  reported as a mismatch.

- **`StartReplay` refuses a recording whose navigation fingerprint disagrees with this process** —
  a different stage, or a build that plans different corridors. The value was already recorded in
  0.12.0 but only reported, so such a file used to load and then drift with nothing to say where.
  The refusal happens before playback starts and before `OnGameStart` fires. Three cases are
  warnings rather than refusals: `0` on either side keeps its "not provided" meaning, and a
  recording that started mid-match describes a rebaked mesh rather than the base asset. This is
  attribution, not integrity — a forged file can rewrite the anchor along with the payload.

- **`FPNavMeshPlacementProbe.TryPrepare(out string reason)`** builds the rebake snapshot up front
  and reports an unsupported base mesh as a value, so a tool can disable its placement UI and show
  why instead of failing at the user's first click. When a stage is unsupported, `TryPlace` returns
  false with the new `FPBuildingRejection.BaseMeshUnsupported` (`IndexA` is -1: no building is at
  fault, the stage is).

- **The editor NavMesh visualizers (Unity window, Godot dock) say WHY an agent will not move.**
  `PathFailed` used to be one word for five situations. The agent row now names the cause against
  the mesh as it stands: off the mesh, standing on blocked ground, destination off the mesh,
  destination blocked, destination outside the agent's plan mask, the failure is *stale* (its cause
  is gone), or there is genuinely no route.

  The pathfinder's diagnostic counters are deliberately not used. The tool shares one
  `FPNavMeshPathfinder` between the agent simulator and the Start/End path preview, so a delta
  cannot be attributed to one agent; the counters never reset; and the failure the tool most needs
  to explain — an agent that a rebake left off-mesh — never calls `FindPath` at all, so no counter
  moves for it. The tool re-walks the guard chain instead, only for rows that actually failed.

- **The visualizers gate their Buildings section on `TryPrepare`**, showing the refusal instead of
  controls that cannot work, and a new **`Dest Snap Max`** knob sets how far a destination click may
  be pulled onto walkable ground. It defaults to the mesh's `GridCellSize`, which is what the
  projection can actually cover.

### Changed

- **The generator's debug dump is opt-in, and no longer rewrites files it did not change.**
  `KlothoGenerator` used to write every generated `.g.cs` to `<projectRoot>/Tools/Generated/<assembly>/`
  on every compilation — creating the folder whether you asked for it or not, and rewriting each
  file unconditionally, so version control that watches timestamps (Plastic, Perforce) saw churn on
  every recompile and an IDE, which runs generators as you type, wrote to disk that often. Reported
  as [#9](https://github.com/xpTURN/Klotho/issues/9).

  The dump is now written **only if `Tools/Generated/` already exists**, and the generator never
  creates it: `mkdir -p Tools/Generated` turns it on, deleting the folder turns it off. A project
  that already has the folder keeps getting the dump — that is the one case where nothing changes
  for you. When it is on, a file whose content already matches is left untouched, timestamp
  included. One consequence to know about: because unchanged types are not rewritten, creating the
  folder while an IDE is running gives you a **partial** dump — only types edited afterwards are
  re-emitted. A complete one needs an IDE restart or a clean build. Turning the dump off needs
  neither.

  The dump was never a build input: nothing references those files, Unity compiles the generator's
  output in memory, and deleting them changes no build. To read generated sources without the dump,
  `dotnet build -p:EmitCompilerGeneratedFiles=true` writes them under `obj/`. Generated code is
  **byte-identical** — this changes when files are written, not what is in them.

- **The retained-footprint stamp walks the broadphase grid instead of the whole mesh.**
  `FPNavMeshRebaker` used to scan every triangle once per retained building, in a single
  time-sliced step that no work-unit budget covers. It now visits only the grid cells the
  footprint's bounding box touches. **Output is bit-identical** (checked against a golden asset with
  1, 8 and 32 retained buildings), allocation is unchanged, and only which triangles the predicate
  is fed has changed. Measured on 51k triangles with 32 retained buildings: **3.55 ms → 0.13 ms**,
  and the cost stops tracking triangle count (205k × 32 is also 0.13 ms). At the Brawler sample's
  stage sizes the old form was already noise; this matters for stages an order of magnitude larger,
  where it was reintroducing the very spike that time-sliced rebaking exists to remove.

- **Brawler sample: bots ask the passable questions.** `BotFSMHelper.SnapDestination` takes an
  `areaMask` and uses the filtered members, so a bot no longer commits to a destination on a
  retained footprint. The two position re-snaps ask the questions *in that order* — the unfiltered
  lookup for "where am I", and only if that answers nothing the filtered projection for "where may
  I go" — because an agent standing on a footprint should be left where it stands and carried out
  by the walk's escape clause, not teleported to a position whose triangle index still names the
  footprint.

  **The frame hash moves only where a retained footprint exists.** Nothing else in the sample makes
  ground impassable, and on plain ground the agent mask intersects every triangle, so all five call
  sites return what they returned before; a session that places no retained building is
  byte-identical and its replays still play back. Where a retained building *is* placed, bot
  destinations and snapped positions differ — identically on every peer, so a desync check will not
  report it and the tests are the only detector, and a replay containing such a placement no longer
  plays back. Concretely: a destination on a footprint used to leave the bot at `PathFailed`; now
  the point is projected to the footprint's edge and the bot walks up to the building.

- **Docs.** `Docs/Navigation.md` covers the tuning, the passable query family and the navigation
  fingerprint; `Docs/Navigation.Rebake.md` covers the base-mesh refusals; `Docs/Replay.md` covers
  the fingerprint check; `Docs/Serialization.md` §9 covers the opt-in dump.

### Fixed

- **A stacked base mesh is refused at load instead of crashing — or, worse, being accepted.** The
  rebaker has always been single-level only, but the guard enforcing that looked for XZ-**duplicate
  vertices**, and stacked levels that share no exact coordinate walked straight past it.
  `FPNavMeshRebaker.CreateSnapshot` now refuses two more families with `NotSupportedException`,
  matching the two refusals it already had:

  **Boundary rings that cross in projection.** The triangulator already refused these, but the
  refusal escaped as an `InvalidOperationException` from wherever the snapshot happened to be built
  — for a tool that builds it lazily, a crash on the user's first click, in an exception type that
  also means "this placement was refused". It is now reported where it belongs, with the two
  offending segments named. The triangulator's own refusal is preserved as the inner exception and
  gained a type, `FPConstraintCrossingException`, which derives from `InvalidOperationException`, so
  existing `catch` blocks are unaffected.

  **Overlaps that do not cross** — a platform nested entirely inside a floor. Nothing crossed, so
  nothing refused it: the inner ring was read as a hole, the platform vanished, the floor beneath it
  was carved away, and the rim kept the platform's height, tilting what was left. Every peer
  computed the same wrong mesh, so no fingerprint comparison could catch it. `CreateSnapshot` now
  rebakes zero buildings and requires the walkable area to come back exactly, in integer
  arithmetic; the message names the area lost. This validation runs on every load, including
  IL2CPP/AOT builds, which is exactly where a silently wrong navmesh would otherwise ship. It costs
  two area sums on the default path (~2 ms on a 22k-triangle asset). Note its limit: it compares one
  number, total walkable area, so damage that happens to preserve area — a hole that moved, two
  equal regions swapped — is not caught by it.

- **A refused removal no longer loses the building.** `FPNavMeshPlacementProbe.TryRemoveAt` dropped
  the placement and *then* rebaked, with nothing kept to put back if the rebake refused. Its note
  claimed a removal cannot be refused, because the remaining set is a subset of one already
  accepted — which stops being true the moment `Rules` changes, and `Rules` is a public setter both
  editors expose: accept two buildings under `ClipOverlap`, tighten the boundary policy to
  `Reject`, remove one, and the survivor is judged under the new rules and loses. The list then no
  longer held a building the scene still showed, and the next successful rebake shipped a mesh
  missing it. The removal is now undone on refusal, exactly as `TryPlace` undoes its append, and an
  out-of-range index throws instead of reading off the end of the list. `TryPlace` also undoes its
  append in a `finally` now, so a rebake that *throws* cannot leave behind a placement that was
  never accepted. Both visualizers show the reason and say the building is still placed, instead of
  silently blanking the status line.

- **A destination snapped onto a building boundary was refused about half the time.** The filtered
  projection returns the closest point on a triangle *edge*, so a destination pushed off a retained
  footprint lands exactly ON the footprint's boundary — a point genuinely inside both triangles.
  `FindPath` then looked the point up again with a lookup that only updates on a *strictly* smaller
  height distance, so on a tie the lower triangle index won; where that was the footprint, the
  endpoint was refused by mask, and that path only bumps `DebugAreaMaskRejectedCount`, so nothing
  appeared in the log. Measured on an 8×8 field with one retained building: of 729 clicks inside the
  footprint, **351 (48%)** produced a destination the projection had certified as walkable and
  `FindPath` then refused. Which positions fail is fixed by triangle numbering, so it reproduces
  exactly per position while looking intermittent overall.

  `FindPath` now resolves its **endpoint** with `FindTriangleForEndpoint`, which breaks a height tie
  toward ground the mask allows. The tie-break is deliberately narrow: it first restricts to the
  candidates that *minimise* the height distance, and only takes the tie between candidates on the
  same surface. A destination on a forbidden upper floor is still refused rather than answered with
  the walkable floor below — a different floor is a different place, not a second reading of the
  same one.

  The **start** keeps the plain lookup. Its mask check is an exemption whose whole value is being
  reported (`DebugMaskedStartCount`), and resolving an ambiguous start toward walkable ground would
  silence that at exactly the boundary positions it exists to report.

  **This affected the Brawler bot, not just the editor tool** — `BotFSMHelper.SnapDestination`
  produces the same boundary points, so 0.12.0's "the bot walks up to the building" held only where
  the triangle numbering happened to favour the walkable side.

- **The visualizers' destination click could not be walked to** *(editor tools)*. Clicking a
  retained building handed `NavAgentComponent.SetDestination` the raw click; `FindPath` refused the
  endpoint by mask and the agent sat at `PathFailed` — on screen, "it has somewhere to go and will
  not move", indistinguishable from being stuck. The click now goes through `ProjectToPassable` with
  the agent's resolved plan mask, and Y is resampled at the snapped XZ (keeping the click's own y
  would pair a moved XZ with an unrelated height, which on a multi-floor mesh lands on the wrong
  floor). When nothing passable is in reach the destination is **not** set: the agent is stopped, so
  the status reads `Idle` rather than `PathFailed`, and the reason is shown in the window along with
  the `Dest Snap Max` reach and the one-cell-ring limit past which no larger value can find
  anything.

  Editor tools only, apart from one engine change: `FPNavAgentSystem.ResolvePlanMask` /
  `ResolveWalkMask` are now `public static`, because a tool that sets per-agent mask overrides must
  fold `0 → DEFAULT_AREA_MASK` exactly as the system does. Duplicating that fold and getting it
  wrong would pass a mask of 0, which shares a bit with nothing and makes every triangle
  impassable — the same symptom this fix removes.

- **`[Off Mesh]` was unreachable in the agent row and now is not** *(editor tools)*. The row's tag
  chain tested "has destination", then "has path", then the triangle index — but the post-rebake
  reseed clears `HasPath` for every agent *before* looking the triangle up, so an agent left
  off-mesh by a rebake always reported `[No Path]`: the symptom, hiding the one cause no counter can
  explain. Off-mesh is checked first now, in both engines.

- **One edited file no longer re-generates every type in the assembly (in an IDE).** Four of the
  generator's per-type pipelines combined against the `Compilation` object itself just to recover
  two strings (project root, assembly name). A compilation is a new instance on every edit, so
  nothing downstream could ever be cached and every type re-ran on every keystroke. They now
  combine against those two strings, which compare by value, and the project root is resolved once
  per compilation instead of once per emitted type. Unity is unaffected — it recompiles a whole
  assembly regardless — and generated output is byte-identical.

### Breaking changes — what to check when you upgrade

- **The navigation fingerprint value changed**, because it now folds the behaviour revision (at 2:
  `FindPath`'s endpoint resolution moved and its tie-break was narrowed). All peers in a match must
  be on the same build, and **replays recorded before this change are refused by `StartReplay`**
  rather than played back into a drift. The tuning term is normalised so that `FPNavTuning.Default`
  contributes nothing, so using the defaults costs you no further change.

- **The frame hash moves on meshes that carry forbidden ground** — retained footprints, blocked
  triangles, or an area mask that excludes something — and only for destinations on the boundary of
  such ground. On ordinary ground every tied candidate is passable, so "first passable" is "first"
  and the answer is bit-identical (verified over 3,969 points on a plain field, 1,281 of them on
  shared edges: zero differences). Where it does move, every peer moves identically, so a desync
  check will not report it.

- **Base meshes that used to load may now be refused** with `NotSupportedException` from
  `FPNavMeshRebaker.CreateSnapshot`. A stacked or self-overlapping base was never supported; it was
  producing a silently wrong navmesh. Flatten the mesh into a single level, or split it.

- **`NavCorridorHelper.SetCorridor` returns `int`** (dropped triangle count) instead of `void`.

- **Samples:** the editor visualizers' `SetAgentDestination` takes an `FPVector3` instead of the
  engine's `Vector3`; callers convert with the `ToFPVector3()` extension. This made the Unity and
  Godot bodies identical, so a fix to one is a fix to both.

## [0.12.0] - 2026-09-04

### Navigation — a building can keep its ground, and each agent decides what that means

Placing a building at runtime used to mean one thing: punch a hole in the navmesh, and every unit
routes around it. A building can now **keep its ground** and be *marked* as a building instead, and
each agent carries **two** area masks — one for planning a route, one for walking it. Set them to
disagree and a unit plans straight through a building it is not allowed to enter, then discovers the
wall by walking into it. That is the shape a game needs for fog of war, stale intel or "attack what
is in the way", and a hole cannot express it at all.

- **`FPBuildingPlacement.Retain` keeps the footprint as triangulated ground.** The footprint still
  goes in as exact constraint edges — its corners are mesh vertices, its sides are triangle edges,
  no triangle straddles the boundary — but the interior is not erased. It is **per placement**, so
  terrain and authored obstacles keep carving. Existing constructors are unchanged and carve, so a
  game that does not ask for retain sees byte-identical meshes.

  `Retain` is a **determinism input, not a presentation choice**: it changes the geometry, so it must
  be a pure function of frame state and agree on every peer, exactly like the placement centre. A
  mode read from local config or a UI toggle diverges the navmesh while the state hash still matches.

- **A retained footprint comes out marked.** Every triangle inside it is stamped
  `FPNavMeshAreas.BUILDING_MASK`, exclusively. `FPNavAgentSystem.DEFAULT_AREA_MASK` is now
  `FPNavMeshAreas.DEFAULT_AGENT_MASK` — every area except the building's — so by default an agent
  neither plans through a retained footprint nor walks into it, while a query that passes
  `FPNavMeshAreas.ALL_AREAS` routes straight through. Area index 1 is reserved for the stamp, and
  `FPNavMeshBuildPipeline.Build` now refuses a bake that carries it, naming the triangle. Both
  editors' NavMesh visualizers shade a retained footprint distinctly, read off the mesh.

  **One limit.** Under `FPBoundaryPlacementPolicy.ClipOverlap` a footprint that crosses the walkable
  boundary is *clipped* when it carves but **refused** when it retains —
  `FPBuildingRejection.TouchesWalkableBoundary`, a value your placement UI can show the player.
  Under `Reject` and `Touch` retain and carve behave identically.

- **`NavAgentComponent` carries its own masks: `PlanAreaMaskOverride` and `WalkAreaMaskOverride`.**
  Plan decides what the agent may ROUTE through, walk what it may ENTER. **Zero means "no
  override"** — that half falls back to `DEFAULT_AREA_MASK`, so an agent that names nothing behaves
  exactly as before these fields existed. The masks are ordinary hashed frame state, so peers that
  disagree desync loudly instead of quietly walking different routes.

  Assign them through **`NavAgentComponent.SetAreaMask`**, which also drops what the old masks
  planned — a mask change moves no geometry, so nothing else invalidates the corridor. It clears the
  corridor, the path flags and the repath cooldown, and it releases a blocked agent. An agent that
  does not have a destination yet stays `Idle`.

- **`FPNavAgentStatus.Blocked` names the stop.** When an agent's corridor leads into ground its own
  walk mask refuses and it has run into it, the agent stops there and says so. It is deliberately
  distinct from `PathFailed`: that one means "no route exists", this one means "a route exists and
  you are not allowed through it", and the two call for opposite responses. It arrives on the tick
  the agent pushes against the edge, not when its velocity happens to reach zero. Without the status
  such a stall is invisible — the unit keeps `Moving` with a valid path.

  **Clearing it is mostly the game's call** — widen the mask, retarget, or destroy what is in the
  way. The one engine-side exception is the event that can make the block untrue on its own: after a
  **navmesh swap**, `ReseedAgents` hands a blocked agent that still has a destination back to the
  planner, so demolishing the building that stopped a unit starts it moving again.

- **The mask blocks going IN, not coming OUT.** A unit that finds itself standing on ground its mask
  forbids — a building dropped on top of it, or a mask narrowed under its feet — can walk out. The
  start triangle is exempt in `FindPath`, and a neighbour the mask refuses is expandable while the
  triangle being expanded *from* is refused too, in the surface walk and the A\* alike. Entry from
  accepted ground is unchanged, the destination is still gated, and the rule cannot ferry an agent
  between two *separate* forbidden regions: the reachable set is exactly the forbidden region you
  stand in plus the accepted ground it touches. `FPNavMeshPathfinder.DebugMaskedStartCount` reports
  a search that began on forbidden ground, so a game can notice the unit a building landed on.

  The same rule holds under crowd pressure: the position-correction pass carries each agent's own
  walk mask, so neighbours can press a unit against a footprint but never into it, while a unit
  already inside one can be pushed out.

- **`areaMask` now gates the surface walk, not just the A\*.** It previously reached `FindPath` and
  stopped there, so following a corridor could slide a unit across ground its own path had refused.
  A refused neighbour is now a wall of the same class as `isBlocked`: the agent slides along its
  edge. On every mesh the bake produces the filter is an identity, so nothing moves for a game that
  does not use masks.

- **Brawler shows the whole path.** `PlaceBuildingCommand.Retain` (and the hex command) travels on
  the wire → `BuildingComponent.Retain` in frame state → the rebaker, so the mode survives rollback
  and join exactly as the placement centre does. `BrawlerGameController.OnBtnPlaceRetainBuilding` /
  `OnBtnPlaceRetainHexBuilding` are ready to wire to buttons, and an editor gizmo outlines every
  building's footprint — red carved, cyan retained — because a retained building otherwise leaves no
  visual trace.

- **The NavMesh visualizer can place buildings and then test movement on the result**, on both
  editors: pick a shape, place it carved or retained, undo, rebake, then run the agent simulator over
  the new mesh — including per-agent masks, so you can watch two agents that differ only in their
  walk mask split at a footprint edge. The data layer behind the tool ships as the public
  `FPNavMeshPlacementProbe` in the runtime rather than in editor code, so it is covered by tests and
  both editors drive one code path.

- **Still not survivable: non-uniform areas across a runtime rebake.** The rebake copies the base
  mesh's uniform `areaMask` over every triangle, so areas stamped at runtime through
  `FPNavMesh.TrianglesMutable` are lost when a building is placed. The rebaker's own building stamp
  is the one exception. Preserving authored area regions needs them kept as assets — a follow-up.

### Navigation — failures that used to be silent now report

`FindPath` could refuse a request without saying why, and three internal caps could bite with no
log line at all. All of them are now counted. Every counter here is diagnostic only — outside the
state hash, the wire and replay — and accumulates over the owning instance's lifetime.

- **Caps:** `FPNavAgentSystem.DebugCollisionResolveTruncatedCount` (past `MAX_AGENTS` = 64 the
  position-correction pass drops the tail of your array), `FPNavMeshPathfinder.DebugCorridorTruncatedCount`
  (past `MAX_CORRIDOR` = 128 a path comes back clamped) and `DebugIterationExhaustedCount` (past
  `MAX_ITERATIONS` = 4096 a search returns `false`). The last one keys off the open set rather than
  the iteration number, so it separates "ask for a shorter path" from "there is genuinely no route".
- **Refusals before the search:** `DebugBlockedEndpointCount` (an endpoint you closed yourself
  through `TrianglesMutable` — a gate, a door), `DebugAreaMaskRejectedCount` (a destination on ground
  the mask forbids; end-point only) and `DebugMaskedStartCount` (the start was on forbidden ground).
  None cost anything on the hot path.
- **`FPNavAgentSystem.Update`'s contract is written down**, including the part that surprises: the
  correction pass writes `Position` only, so a velocity-authoritative integration never observes it
  and can read a non-zero truncation count with no behavioural change at all.

### Navigation — run the constrained triangulation on your own constraint set

- **`FPConstrainedDelaunay.BuildSnapshot` and `TriangulateFromSnapshot` are public**, with
  `CdtSnapshot` as an opaque handle. Build a base snapshot from your own vertices and constraint
  edges once, then resume it per set of holes — the expensive half is the build, and it is shared
  across resumes. The triangle indices feed the already-public
  `FPNavMeshBuildPipeline.BuildFromConformingTriangulation`, which takes a `previous` mesh, so a
  caller-authored pipeline keeps the incremental patch path. What it does not get is time-slicing:
  this entry point runs to completion.

  A resume does **not** weld duplicate coordinates (your constraint indices are positional, so
  welding would renumber your pairs). That requirement is now enforced in release builds too: a hole
  duplicating a base vertex or an earlier hole throws `InvalidOperationException` naming the
  coordinate. The check is O(holes) on the public path and costs the engine's own rebake nothing.

- **Inserting the same constraint segment twice is now a documented contract**, on both entry
  points. Marking a constraint ORs the wall bit and *toggles* the parity bit, so an even count keeps
  the wall and contributes nothing to the erase pass — that is what lets a seam block movement
  without carving the region beside it, and it is how retain mode works. Behaviour is unchanged;
  what changed is that it is stated and pinned by tests. Two limits come with it: an
  odd-multiplicity **open** chain is undefined, and a constraint pair whose endpoints weld to the
  same vertex is dropped entirely rather than becoming a parity-neutral wall.

### Navigation — what a move order actually costs (measured)

- **[`Navigation.md` § Crowd Scaling](Docs/Navigation.md#crowd-scaling)** now carries measurements
  instead of estimates. The headline: the built-in ceiling binds at the **order tick**, not at ORCA.
  At 800 agents on a 192×192-unit field, the tick where everyone receives the order costs ~970 ms
  against ~16 ms of steady-state following — and ~42% of those searches return no path at all,
  silently, after burning the full A\* budget.

  `Update` is caller-driven, so `MAX_AGENTS` is a **per-call** cap: 50 calls of 16 agents measured
  6.3 ms against 16.3 ms for one call of 800, and corrected all 800 agents instead of 64. The
  section documents that call pattern, the avoidance quality it trades at cluster boundaries, a
  worked partitioner you can copy (sort by cell, break at each cell change and again at the cap),
  and the rule that makes it safe: the partition is simulation input, so it must be a function of
  positions and entity ids — index chunking diverges. `MAX_AGENTS` and `BFS_FRONTIER_CAP` were
  missing from the constants table and are now listed.

### Physics — the contact snapshot says when it is showing you less than it has

- **`FPPhysicsWorld` exposes the snapshot totals and per-kind truncation counters**, and
  `IFPPhysicsWorldProvider` hands them to the debug views as one `FPContactSnapshotStats` value.

  The contact and trigger copies that feed the Unity and Godot visualizers are capped at the
  caller's buffer (256 / 256 / 64). The cap is correct — the simulation consumes its own lists, so a
  dropped tail changes nothing but the picture — but it was **silent**: the overlay left visibly
  overlapping bodies uncoloured, and the per-body list showed *no contacts* for exactly the body
  someone had come to inspect. A caller could not even detect it, because `copied == buffer.Length`
  cannot tell a full buffer from a dropped tail.

  So the totals are exposed (`DebugContactCount`, `DebugStaticContactCount`, `DebugTriggerPairCount`
  — last-`Step` values, not accumulators), the views render *copied/total* with a warning when they
  differ, and `DebugContactCopyTruncatedCount` and its two siblings count truncations for the ticks
  a once-per-frame view never samples. Truncation itself is not reverted. Note that the totals
  include speculative (CCD) contacts, which the overlay never highlights, so a lower highlight count
  is normal even at zero truncation.

### Fixed

- **An agent standing exactly on an obstacle corner no longer throws.** In ORCA's segment-obstacle
  test the closed end of a segment fell between the guards and reached a division by the distance to
  that corner — zero when the agent stands on it, and negative under a square root when it stands
  inside the corner's clearance. Both threw. It is not an exotic position: agent coordinates and
  obstacle ring vertices live on the same lattice, and a runtime rebake can drop a new hole ring
  where an agent already stands. The two ends of a segment now agree, which matters because every
  shared ring vertex is one segment's end and the next one's start.

### Breaking changes — what to change when you upgrade

- **`FPNavAgentSystem.ConstrainToNavMesh` takes a required `areaMask`.** Source-breaking; wire- and
  asset-compatible. It now pairs with the **walk** mask, because "where may this agent stand" is the
  walk's question, not the path's. **Migration: pass the agent's `WalkAreaMaskOverride`, or
  `FPNavAgentSystem.DEFAULT_AREA_MASK` when that is zero.**

- **`FPNavMeshQuery.MoveAlongSurface` and `MoveAlongSurfaceWithVisited` take an `areaMask`** in
  fourth position — `(startPos, endPos, startTri, areaMask, multiFloorYThreshold, …)`.
  Source-breaking; wire-, asset-, hash- and replay-compatible. **Migration is mechanical: pass `~0`
  for the previous behaviour** (or `FPNavAgentSystem.DEFAULT_AREA_MASK`, which is the same value and
  says why). Required rather than defaulted because the mask is a determinism input, not a tuning
  knob — a default would let the next movement path be written without consulting it.

- **`NavAgentComponent` grew: 708 → 716 bytes in memory, 700 → 708 on the wire**, and
  **`ReplayMetadata.CURRENT_VERSION` moves 5 → 6 with it. Existing recordings must be re-recorded.**
  A version-5 stream no longer matches what this build reads, and the mismatch does not announce
  itself: component sizes are read without being compared, so an old block is misread rather than
  skipped and every type after it is corrupted in turn. Both sizes are now pinned by tests.

- **`FPNavAgentStatus` gains `Blocked`.** Additive, but a `switch` over the enum needs a `default:`.

- **`IFPPhysicsWorldProvider` gains `GetSnapshotStats()`.** Source-breaking for outside
  implementations; wire-, asset-, hash- and replay-compatible. **Migration: return the value the
  engine hands you** — forward `PhysicsSystem.GetSnapshotStats()` if you wrap one, or build the
  struct at your own copy site so `copied` and `total` come from the same tick. Not defaulted on
  purpose: a default would have to report `total == copied`, which reads as "nothing was truncated".

## [0.11.1] - 2026-09-02

### Added — diagnostics

- **The engine now says so when a fingerprint source is registered more than once.** The static environment fingerprint takes its three terms through `GetSystem<T>()`, which returns the **first registered match** — so a game with two `INavFingerprintSource` systems (a second navmesh for flyers, say) has exactly one mesh cross-checked at join and the other outside every check, with *which one* decided by wiring order. That was silent, and silence was the better half of it: the check is independent of the state hash, so a divergence in the uncovered source surfaces several ticks later as a dynamic-body/agent desync **while the static comparison reports a match** — you go looking at agent positions for a bug that is in a mesh. The warning names the interface, the count, and the implementation that is actually folded, and carries the two ways out (fold the extras into `IGameFingerprintSource.GetGameFingerprint()`, or call `GetSystems<T>(List<T>)` and fold them yourself). It covers all three sources, not just navigation — `IStaticColliderService` and `IGameFingerprintSource` are resolved the same way, and the game slot is the likeliest to be split across systems precisely because it is the slot we tell you to use.

  **Diagnostic only** — no fingerprint term, wire value, or selection rule changes; `GetSystem<T>` still folds the first match. It is a warning rather than an error because a second source can be a deliberate choice (folded into the game slot instead), and it says so: a line you already handle is marked a known false positive. Emitted **once per engine**, at the first fingerprint computation rather than at startup — `AddSystem` is public, so the engine has no moment guaranteed to be after your wiring, and auditing where the fingerprint is actually resolved means the audit sees exactly what the comparison sees. Sources registered after that first computation are not examined.

## [0.11.0] - 2026-09-01

### Added — single-player entry

- **`KlothoSessionFlow.StartLocal(simCfg, sessionCfg, roomName?)` starts a one-player session in one call.** A solo match already worked as a P2P host with nobody in it, but assembling it meant `StartHost` + `HostGame` + `SetReady` in that exact order with `MinPlayers = 1` remembered in the inspector — and both ways of getting it wrong are silent: `SetReady` before `HostGame` returns without a log, and any other `MinPlayers` leaves the start gate false forever. `StartLocal` folds the sequence, including the auto-`PlayerConfig` send that the host path cannot do (it runs before `HostGame` assigns an identity; `StartLocal` owns the ordering and fires it after). The passed `ISessionConfig` is **copied** and `MinPlayers` forced to 1 on the copy — your object is never written to, which matters because Unity's `USessionConfig` is a `ScriptableObject` whose play-mode edits persist. Everything else stays as authored, including `MaxPlayers` (games derive bot id ranges from it) and `CountdownDurationMs` (the default 3000 means the returned session does nothing for three seconds — author `0` for an instant start).

- **`NullTransport` — an `INetworkTransport` with no socket**, for `StartLocal`. Every send is dropped and no event is ever raised, so a single-player build binds no port and triggers no firewall prompt. `Listen` and `Connect` return `false` on purpose: reporting success would tell a game that remote players can arrive, and `StartHostAndListen` already reads `false` as a bind failure and tears the session down.

- **`SessionEntryKind.Local`.** `IKlothoSessionObserver.OnSessionCreated` reports it for `StartLocal` sessions. The value is appended last, so existing ordinals are unchanged and existing code still compiles — but a `kind == SessionEntryKind.Host` branch will **not** see a local session. Games adopting `StartLocal` should extend those branches; the distinction is deliberate, since "a room others can join" and "alone for the whole match" need different UI and different result handling.

- **Replay recording is now opt-out: `KlothoFlowSetupBuilder.WithoutReplayRecording()`** (`KlothoFlowSetup.EnableReplayRecording`, default `true`). Per-peer and never on the wire — recording is a decision about this machine's memory, not something a host imposes on everyone. Use it for a long solo session that will never save a replay: the recorder's buffer grows with the match and is bounded only by its end. Turning it off does **not** disable the host's tick-0 bootstrap state or the pre-tick-0 divergence hash; both are taken regardless. `Build()` warns (and `Build(strict: true)` throws) when it is combined with `WithReplaySave`, since there would be nothing to save.

### Added — replay: the file now carries what it takes to re-run it

- **The replay file records what it was recorded against.** Four fingerprints (component-registry layout, static colliders, navmesh, and the game's own `IGameFingerprintSource` slot), the initial snapshot's hash **and the tick it was taken at**, a completion marker, and the two process-global layout inputs (`PrunedComponentTypeIds`, the per-component maxCount overrides). All are on `IReplayMetadata`. The point is *attribution*: when a re-simulation disagrees with the recording, these say whether the run was made by a different build or different content, which is the difference between "this player cheated" and "you are verifying it wrong". Nothing here is signed and every value is a non-cryptographic fold, so a forger rewrites them along with the payload — what they buy is the ability to dismiss an honest client's failure.

  The fingerprints are captured **at the same instant as the snapshot**, not at recording start: the navigation term moves with runtime rebakes, so any other moment would describe a world the recorded inputs never ran in. `0` in a fingerprint means "no such source registered" and is normal for a game with none.

  The two layout inputs are **recorded, not restored**. The component layout is frozen process-wide before any replay loads, so `ToSimulationConfig()` deliberately leaves them out rather than assigning values that could not take effect; a verifier reads them to *start* a matching process.

- **`IReplayMetadata.EndReason` (`ReplayEndReason`) says why a recording ended** — `Normal` for an ordinary stop (a dropped unconfirmed tail is still normal), `CorrectiveReset` / `ResyncRequest` for a desync-recovery truncation. A replay shorter than the match is honest, and this is how a reader tells that apart from a suspicious one instead of guessing from `TotalTicks`. `Unspecified` (`0`) means nobody stamped a reason and is a bug in whatever ended the recording — the value exists so that case is visible rather than indistinguishable from a clean end.

- **`IReplayMetadata.InitialRoster` records the participants the tick-0 world was built from, in creation order** (`IReplaySystem.SetInitialRoster`). The order is state-hash input — participant entities are created by walking the list — so late joiners must never be appended to it, which is why it is not called `ActivePlayerIds`. It is recorded **only by a peer that built tick 0 itself**, so an SD client's recording leaves it empty; that emptiness is the signal "this replay cannot be reconstructed" and there is no separate flag. `InitialRoster.Count` must equal `PlayerCount` when it is non-empty; any other disagreement is treated as a corrupted file.

- **A replay also records the per-player data the tick-0 world was built from** (`IReplayMetadata.InitialEntitlementData` + `InitialEntitlementLengths`, index-parallel to `InitialRoster`), and `PlayerJoinCommand` carries the joining player's copy so a late join reproduces too. Without this, playback read "nothing was issued" — the engine sources such values from the network service and a replay session has none — and the rebuilt world differed with **identical entity and component counts**, which reads as a determinism bug rather than a missing input. The failure was not one-directional: a diverged re-simulation whose result happened to match the recorded claim would have been reported *verified*.

- **`IKlothoEngine.GetPlayerEntitlement` answers from the recording when no network service exists.** Game code is unchanged — it keeps calling the same accessor, and the live path still wins: a network service that answers `null` has *answered* (that player was issued nothing), so the recorded table is consulted only when there is nobody to ask. Reversing that order would make a **live** match seed tick 0 as though nothing had been issued.

### Added — replay: tick 0 is rebuilt, and the state can be hashed at any tick

- **A verifier can rebuild tick 0 instead of trusting the recorded snapshot.** Re-simulation is authoritative about what the recorded *inputs* produce and says nothing about the state they start from — which was bytes the recording peer wrote, and forging them took no simulation at all. `KlothoEngine.StartReplay(data, ReplayInitialState.Reconstruct)` (threaded through `KlothoSessionFlow.StartReplay` / `StartReplayFromFile`) reconstructs the initial world from the recorded roster, seed and config through the same `BuildInitialWorld` a live match runs, and never reads the snapshot bytes — so substituting them achieves nothing. `RestoreSnapshot` remains the default and is what a viewer wants; reconstruction needs game callbacks (`OnInitializeWorld` runs) and is for verification.

  The engine reports both `ReplayTick0Reconstructed` and `ReplayTick0Hash`, and Brawler's `--verify` prints them as **`tick0=reconstructed|restored`** and **`tick0hash=ok|mismatch`** — two fields, not one, because the difference is load-bearing: a verified *restore* means only "these inputs produce this result", while a verified *rebuild* also means the starting point is this build's own. A rebuilt state that disagrees with the recorded hash is **unverifiable (`20`), never a cheat verdict** — its commonest cause is a content revision no anchor covers.

  **What is left open**: after the rebuild a forger no longer picks an arbitrary starting state, only the four inputs that produce one (roster, seed, stage, match config), all still the recording peer's. Closing that needs a server-issued seed and a signature, neither of which the format has.

- **`KlothoEngine.CurrentStateHash` folds the state the simulation holds right now, exactly the way `ReplayTick0Hash` does** — so the two are comparable, and so a value taken after playback covers every component a match result does not project. It is a **differential** signal, not a claim check: no end hash is recorded, so there is nothing in the file to check it against. What it buys is the case a result comparison is blind to — a re-simulation that diverged mid-match can still arrive at the same winner, and then a broken playback verifies green. Verification had a byte comparison at tick 0 and nothing at all over the thousands of ticks after it. On `KlothoEngine`, not on the interface.

- **Brawler's match config carries the room capacity** (`BrawlerMatchConfigData.MaxPlayers`), and every peer takes bot numbering from it instead of from its own `SessionConfig`. Bot ids are numbered past `maxPlayers` and their spawn slots follow from that id, which makes the capacity tick-0 state: with it living only in each peer's local config, a verifier rebuilding tick 0 had no way to know it — and a P2P guest whose local value differed would have built different bots. `0` means "not stamped" and consumers fall back to their local value (the dev lobby issues no capacity), while `--verify` refuses to rebuild without one (`20 matchConfig=noMaxPlayers`) rather than guessing: a guess builds a world with identical entity and component counts and a different hash, which reads as a determinism failure.

### Added — replay: `--verify` re-runs a recording in the server build (Brawler sample)

- **`dotnet run --project Samples/Brawler/Server -- --verify <replay.rply>` re-simulates a replay and compares the result it derives with the result the client claimed.** A mode of the existing dedicated server rather than a second executable, so the verifier and the room server compile from one set of game sources and read one set of baked assets — a verifier that resolved stage geometry through its own copy could disagree with the server about what stage 2 is, and only the replay's environment fingerprint would notice.

  **Exit codes are the verdict**: `0` verified, `10` claim mismatch (a cheat suspicion — and a *successful* run), `20` unverifiable, `30` unreadable file, `2` usage (an unknown option, or no path at all). `1`–`9` remain process failure, as everywhere else in that binary. The gap is deliberate: a crashed verifier must never read as a detected cheat. Each run also prints one machine-readable line naming *why*, and the process returns the worst verdict of the batch.

  **Unverifiable is not a pass.** A re-simulation always agrees with itself, so `Brawler` stamps what it claims happened into the replay's `GameCustomData` at match end (`BrawlerReplayClaim`) and the verifier compares against it. A replay with no claim, with absent (all-zero) anchors, with an anchor that disagrees, or one a desync recovery truncated, is reported unverifiable — never verified. The first two of those are things an attacker controls directly, which is why absence is a verdict rather than a shrug.

  **What it does not do**: the anchors are unsigned folds that a forger rewrites along with the payload, and there is no per-tick hash track — so a mismatch says *that* the runs diverged, not *where*. (The tick-0 state is not the client's bytes — see the section above.) See Docs/Replay.md §10.

- **The verdict line says how much of the environment it actually compared**: `anchors=ok:3/3`, `partial:n/3(names)` or `unchecked`. An environment term is compared only when *both* sides carry a value, and zero is a legitimate "not provided" — a game that registers no `IGameFingerprintSource` reports 0 there — so a count is the only honest form: "one term matched and two were never looked at" must not read as a full environment match. A file carrying **none** of the three environment terms is `unverifiable` rather than verified: there is nothing to attribute a divergence with, which is what that verdict means. Games that register none of the three sources are affected by design. `tick0=`, `tick0hash=` and `endhash=0x…` ride the same line — the last one on every line that gets that far, the claimless one included, since the line with nothing else to compare is exactly the one that needs it.

- **The verdict line also says *which match* the file belongs to.** `match=<id>` when the lobby issued one, and otherwise the reason it cannot be said: `unattributed` (the payload carries no identity — a solo, P2P or lobbyless-server match authors its own config; normal), `legacy-payload` (the game payload predates the identity field; old, not suspicious — told apart by payload *length*, since `BrawlerMatchConfig.Encode` is fixed-width and an older blob is simply shorter, whereas a current payload with no bots and no stamped values decodes to the same zeros an old one does). It deliberately does not report *"an identity was expected and is missing"*: that needs to know the match was lobby-issued, and nothing in the file says so — a lobby's payload and a lobbyless server's have the same fields and both stamp a capacity, so inferring an issuer would mark every lobbyless-server and P2P-host recording as suspicious. Whether an identity was *owed* is for whoever holds the issue record. Kept separate from the exit code on purpose — *"is this file honest"* and *"which match is it"* are different questions, and a file with no identity can be perfectly verified while proving nothing about a specific match. Without an identity nothing stops a player from running a one-shot attempt repeatedly and submitting only the best outcome; every one of those files is honest.

- **`BrawlerMatchConfigData` carries the lobby's match instance id** (`FixedString64`), and the dev lobby stamps it along with the room capacity. It rides the match config because that is what the core propagates to every peer *and spectator*, so it lands in every peer's replay metadata with **no replay-format change**. The replay's own `SessionId` is not usable for this: it is a local `Guid.NewGuid()`, different in every peer's recording. The lobby **refuses** to issue an id that does not fit the 62-byte budget rather than stamping a truncated one — two ids cut to the same value would merge two different matches.

- **`--save-replays <dir>` writes each room's replay when its recording stops** (off by default). The server records either way, so without this the buffer grows for the whole match (~114 bytes per tick per room) and is discarded — the one combination that pays the cost and gets nothing. The server's file is the only server-driven recording that can be *rebuilt* rather than restored (a client receives its initial state from the server and carries no tick-0 roster), and it is the authority's own record when a result is disputed. Files are named after the match identity, never a fixed name.

- **`--verify … --log=<level>` opens the simulation log for a diagnostic run.** The default stays `Warning`: a 5,000-tick playback at `Information` prints the game's whole per-tick chatter. Brawler's join-time loadout seed logs its masks there (`[Loadout] tick=… pid=… bytes=…`), which are otherwise invisible — they are seed state no line printed and the match result barely projects, and `bytes=0` on playback means "nothing answered, so this seeded *all owned*", which is not what a gated player had. The level is checked with `Enum.IsDefined` and not only `TryParse` (which accepts any *number*, so `--log=999` would parse into an undefined level and silence the run); a bad value warns and keeps the default rather than failing the batch, because a log level says nothing about whether the replays verify. Every token beginning with `--` is an option, never a path — a replay path never begins with `--`, and even on POSIX such a file has to be spelled `./--x.rply` — and an unrecognised one exits `2` naming the token, so a typo can never be reported as an unreadable file.

- **Docs/Replay.md §10** gains the comparison protocol: which record is authoritative per match kind (dedicated+lobby / dedicated lobbyless / P2P / solo), the attribution axis, and when to turn server-side recording on — or off.

### Fixed — replay: a replayed late joiner now enters the world

- **The join tick was not wired on the replay path.** A replay session is built through the callbacks overload of `KlothoEngine.Initialize`, and both join subscriptions (`OnPlayerJoinedNotification` → participant slot + the game's `OnPlayerJoinedWorld`, and `OnPlayerJoinedEntitlement` → the replay entitlement table) existed only in the *networked* overload. So playing back a match with a late join created no participant slot for the joiner, never ran the game's join-time seed, and read none of the per-player data the file carried for that player — while the recording itself was correct throughout. The subscriptions now also happen on the replay path (the spectator path, which builds its world from full states rather than a command stream, deliberately stays out).

  **Any replay of a match with a late join has been diverging since long before the per-player record existed** — the participant slot alone predates it by months. Nothing reported it: tick 0 was byte-compared and matched, the final result matched the claim, and the whole middle had no check to fail. In the match that exposed it, the replayed joiner's spawn landed on a recycled entity index (`14/v3`) where the live match had allocated a fresh one (`18/v1`) — a divergence of exactly the two entity creations that were missing — and the verdict still read `verified`.

- **Replays of late-join matches change trajectory with this fix, and the direction is diagnostic.** Playback now converges on what the live match did, so a verdict that moves should move from `10` (claim mismatch) toward `0`. A file that goes `0` → `10` after upgrading is evidence against the fix or against the file, not a normal consequence of it.

- **New gates**: the engine-side join wiring (`Samples/Klotho.Runtime.Tests`, including a scope guard that keeps the bare overload out of the join path) and the end of the chain into game state — a late joiner's loadout seed, checked in both directions, since an unread entitlement decodes to *everything owned* and would make a restricted player stronger rather than weaker (Brawler server `--test`).

### Changed — one SessionConfig per room

- **`SessionConfig.Clone()`** (public, memberwise — mirrors `SimulationConfig.Clone`). A caller that needs its own instance had only the internal `CopyOf`, which names every field because it converts from any `ISessionConfig`; a hand-copied list in a sample would silently drop the next field somebody adds.

- **The Brawler dedicated server now builds a SessionConfig per room** (`WithSessionConfig(matchCtx => …)`) instead of handing every room one shared instance. No value changes today — it removes the shared mutable object and opens the seam a per-match seed uses, since the factory receives the resolved `MatchConfigContext`.

### Fixed — physics contacts: the A→B normal contract, and a bounded snapshot copy

- **`sphere↔capsule`, `sphere↔mesh` and `capsule↔mesh` contacts returned the normal backwards**, so overlapping bodies were pushed *into* each other instead of apart, and a sphere or capsule resting on a **static mesh floor was pushed down through it**. Reproduced: two bodies 1.5 apart ended up 1.108 apart; a capsule penetrating a mesh floor by 0.15 sank a further 0.11 per step. The three pairs are corrected in `NarrowphaseDispatch` — the primitive tests in `CollisionTests` keep their own sign, and the dispatch's `Flipped()` corrections (10 call sites, `Test` and `TestMulti` alike) now cover every reversed pair rather than some of them. Static **box** colliders were always correct, and the bug could never surface as a desync — every peer computed the same wrong result. Reported by @snizkorod in [#7](https://github.com/xpTURN/Klotho/issues/7).

- **`NarrowphaseDispatch`'s typed shape overloads now use the same A→B convention as the `FPCollider` dispatch.** `Test(ref FPSphereShape, ref FPBoxShape)` and the sphere/capsule pair previously returned B→A, so the same logical query gave opposite normals depending on which overload you reached for. Only the collider path is used inside the engine; game code calling the typed overloads directly will see the sign change.

- **`SetSkipStaticGroundResponse`'s slope band is now defined on the static surface normal**, so it behaves the same for every collider type. It previously read the raw contact normal, which meant the "don't push a body standing on a walkable slope" rule fired **only for mesh colliders — and only because their normal was inverted**; the same 30° slope built from a box collider was never skipped. Measured: a moving sphere on a 30° slope now skips the response on both mesh and box (it previously skipped on mesh, and took a 0.299 push on box), while near-flat ground (≥ 0.95) keeps its response as before. **This changes behaviour** for games that use `SetSkipStaticGroundResponse(true)` with tilted box statics — the Brawler sample is one.

  Physics-driven scenarios therefore produce different state hashes than before. Replay files stay loadable (no layout change), but a recording made before this change will not re-play bit-identically.

- **`FPPhysicsWorld.CopyContactsTo` / `CopyStaticContactsTo` / `CopyTriggerPairsTo` now copy at most `buffer.Length` entries** and report what they actually copied. They previously wrote `list.Count` entries into a caller-supplied array with no bound, and the engine's own caller (`PhysicsSystem`) hands them fixed 256- and 64-entry buffers — so a body count large enough to produce more contacts than fit turned a debug view into an `IndexOutOfRangeException` in the middle of the tick. These three views feed the debug visualizers only, so the tail is dropped rather than grown: no simulation state is involved, and the cap is the caller's array length, which is identical on every peer. A `null` buffer now yields `0` instead of throwing. Reported in [#7](https://github.com/xpTURN/Klotho/issues/7).

### Fixed — a build no longer opens its log file where it cannot write

- **`KlothoLogger.CreateDefault` takes a `directory`, and when it is omitted the default is an absolute writable path per platform** — the project root in the Editor, `Application.persistentDataPath` in a Windows/iOS/Android build. The `RollingFile` sink's own default (`"Logs"`) is a *relative* path, so it resolves against the process working directory: the project root in the Editor, where nothing ever failed, but a read-only install folder (Windows) or a sandboxed bundle root (iOS/Android) in a build, where the directory cannot be created — and since the sink opens its file on first write, that surfaced as an exception thrown out of the **first log call**. Existing calls compile unchanged; their log files move to the new default root.

- **The Brawler sample resolves its replay path the same way** (`GetUserDataPath`), and passes that root to the logger so logs and replays land together on every platform. `Application.dataPath + "/../Replays"` only holds in the Editor: a build's `dataPath` is the install folder (Windows) or inside the `.app` bundle (iOS), so going one level up and writing there fails. The helper builds the path string only — directories are still created by whoever writes first (`ReplaySystem`, the rolling-file sink).

### Breaking changes

- **Replay files are no longer backward compatible, and the loader now says so.** `ReplayMetadata.CURRENT_VERSION` is **5** and the guard is `!=`, not `>`: a file from any other version is rejected outright instead of being read with the current layout. The old `>` guard let every earlier version through to be misparsed, and version `2` is skipped deliberately — it was issued briefly once before and files carrying it exist. Existing `.rply` files will not load; re-record them. An empty per-player record is valid — most matches have no issuer — so it is the version, not the field, that distinguishes an older file. The rejection reason now travels in `ReplayLoadException.Message` (it used to be buried in `InnerException`, so a game showing `e.Message` printed only "deserialize failed").

  Brawler's own match-config payload grew too (4 → 72 bytes: the room capacity, then the match identity), so a Brawler replay recorded before this release decodes as `legacy-payload` even where the replay layout would have read it. Re-record those as well.

- **`IReplaySystem.SetInitialStateSnapshot` takes the snapshot's tick**: `(byte[] snapshot, long hash, int tick)`. The hash previously reached only the `OnInitialStateSnapshotSet` event and never the file, and the tick did not exist at all — a snapshot hash that cannot say which tick it hashes is not an anchor. Only game code with a custom recorder calls this; the engine injects it on every ordinary path. `IReplayRecorder.StopRecording` gains an optional `ReplayEndReason` (defaulted, so existing calls compile unchanged).

- **`PlayerJoinCommand` gained a variable-length field** (`byte[] Entitlement`), so its serialized layout differs from earlier builds — peers and servers must run matching builds, as always. Commands are length-prefixed on the wire and in the replay buffer, so only `GetSerializedSize` had to follow. Game code constructing this command directly must **always assign the field, `null` included**: it is the command's first reference field and `CommandPool` does not clear fields, so a rented instance can still hold the previous joiner's bytes.

- **`ISessionConfig.RandomSeed` is now the authored request, not the last effective seed.** The documented contract — *0 is auto-replaced on the host*, therefore a non-zero value is used — was not implemented: `StartGame` drew a fresh `Environment.TickCount` on every match and discarded whatever was authored, on the P2P host and the dedicated server alike. The substitution has moved from session build time to match start, so a pinned seed now reaches the match, replay metadata included. Two consequences for game code:
  - **The config field is no longer written back with the effective seed.** It stays what you authored for the life of the session — commonly `0`. Code reading `engine.SessionConfig.RandomSeed` after game start used to get the seed in play and now gets the authored value; read `IKlothoEngine.RandomSeed` (or the network service's `RandomSeed`) instead. Guests are unaffected: their config was never authored, and late-join / reconnect / spectator / SD-client paths still carry the received effective value.
  - **A seed pinned on a `SessionConfig` shared across rooms makes every room run the same match.** `WithSessionConfig(value)` hands one instance to all rooms. `RoomManager` warns once when a room is created carrying a non-zero seed a live room already holds — compared by *value*, so a per-match factory that clones a pinned config is caught too, not just the shared instance. Use the per-match factory overload (or `SessionConfig.Clone`, new above) to give each room its own. Sequential reuse in a single-room server is silent.

  `0` keeps meaning "generate one", so that single value still cannot be pinned explicitly; every other `int` can, negatives included. No wire or replay-file format change — the seed travels in the existing `GameStartMessage.RandomSeed` field and replays recorded before this change play back identically.

### Tooling

- **`Tools/run-all-tests.sh` now runs the Brawler server's own `--test` suite.** That suite is the only cover over multi-room lifecycle, the replay verifier and game-side join seeding, and the runner did not know it existed — which is how a newly written join-seeding gate could sit outside the one command that claims to run everything. It follows the runner's existing design: each configuration is run and tee'd to `servertest-brawler-<cfg>.log`, and the summary parses only that file, one row per configuration (`--no-server-test` skips it, `SERVER_RC` folds into the exit code). Rows are deliberately not split per sub-suite — sub-suites keep being added and renamed, and an `expected` list enumerating them breaks every time. One pre-existing property now bites wider: the runner writes a fixed `Logs/test-results` and clears it on start, so it is **not safe to run twice concurrently**, and the server logs now share that directory.

### Docs

- **The ECS memory guide now says that reservation costs tick *time*, not only bytes.** `Frame.CopyFrom` is one `Buffer.BlockCopy` over the whole reserved heap, executed every tick by the history ring, so a component type you never spawn is copied in full forever — which makes `maxCount` and pruning latency levers as much as memory levers. The guide described them only as memory levers; a user pruned two unused types out of a 6.31 MiB heap and cut it to 2.45 MiB — a 61% reduction that the per-tick copy follows, because the copy is one `BlockCopy` over the reserved extent — before the connection was documented anywhere. (Their absolute per-tick microseconds were Editor figures they later qualified as debug-guard inflated, so the guide quotes the ratio and tells you to measure the absolute cost in a player build.) See `Docs/ECSMemoryOptimization.md` §1.

- **The RTS profile in the configuration guide now states the navigation ceiling.** The profile recommends `MaxEntities` 1024+, while the stock navigation layer is sized for tens of agents and does not fail loudly past that: `ResolveCollisions` separates at most 64 agents per tick (the rest are silently skipped), ORCA neighbour selection is an uncapped O(N²) scan, pathfinding has no per-tick global budget, and a corridor is capped at 128 triangles. The note also explains why these are compile-time constants (they are determinism inputs) and what to build on top for unit counts in the hundreds. See `Docs/SimulationConfigGuide.md` §3.4.

## [0.10.0] - 2026-08-29

### Views — a snapshot view draws verified state, and only verified state

- **Both interpolation endpoints are now guaranteed Verified.** `RenderClock.VerifiedBaseTick` could run past `LastVerifiedTick` — from 50 ms of drift onward at a 25 ms tick with `delay 2` — and `FrameRingBuffer` hands back predicted, rollback-mutable frames without complaint, so the view drew prediction on the path that exists to avoid it. The clock now clamps its render-time scalar (after the ±10-tick catch-up snap) to hold `base + 1 <= LastVerifiedTick`, and `GetSnapshotPose` invalidates either slot past the boundary — which the clamp cannot cover at `LastVerifiedTick == 0`, nor for the one frame after a backward move of `LastVerifiedTick` (desync ladder, FullState restore, spectator resync). An invalidated slot routes into the existing single-endpoint hold or the newest-Verified fallback. `InterpolationDelayTicks` now documents `lastVerified - delay` as the target the clock converges on rather than a value it holds, and `Timescale` as the *requested* rate. Godot mirrors it.

- **A snapshot view keeps drawing after the local prediction has destroyed the entity.** The live-Predicted existence check was a gate for both paths — correct for CSP, wrong for the snapshot path, where an entity killed by prediction before the server confirmed it froze on screen for the entire lead. It is now a fallback condition: only "no data on either timeline" writes nothing. The root transform (`Uninterpolated*`, the collision/raycast reference) takes the window's `alpha = 0` endpoint instead of the predicted pose, and `param.Teleported` comes from the interpolator's verdict.

- **The pose fallback order is now window → birth pose → newest Verified → Predicted → write nothing.** The old fallback went straight to the live Predicted pose, `lead + delay` ticks ahead of the render clock, so a freshly spawned remote entity appeared, advanced, then snapped *backward* when the window reached its birth tick (≈100 ms at `delay 2`, `lead 4`). `GetSnapshotPose` now scans between the window and the newest Verified frame and holds the oldest frame carrying the entity — the pose the window will show first. Predicted is reached only when no Verified frame exists at all (session start, late join before the ring fills, FullState restore). The scan is bounded by the verified boundary and by the frame ring. Only entities that move immediately after spawning are affected; Godot mirrors it.

- **A snapshot-interpolated view now outlives its entity until the render clock reaches the death.** Lifetime was decided from the Verified frame while the view rendered `delay` ticks behind it, so destroying on the lifetime criterion silently discarded the last `delay` ticks of motion. CSP views are untouched — their lifetime tick and render tick are the same. Four consequences:
  - **The active-view dictionary is keyed by `EntityRef.ToId()` instead of `EntityRef.Index`**, so a dying view and the new occupant of its slot coexist as ordinary entries; with the Index alone, `TrySpawn`'s rebind destroyed the dying view as soon as the Predicted pass saw the new occupant. `_pendingEntityVersion` is gone with it, and with it the branch where a second in-flight spawn cancelled the first's completion — reachable only when `EntityViewFactory.CreateAsync` is overridden with a genuinely asynchronous load. No public member exposed the dictionary.
  - **A view inside the grace no longer receives `OnUpdateView`** — the entity it draws can no longer be looked up in the frame. Per-frame interpolation continues; per-tick logic hung off that hook stops `delay` ticks before the view disappears.
  - **A view inside the grace stays in `PlayerViewRegistry`, and `OnLocalViewUnregistered` fires when it is destroyed.** Unbinding on the way in left the player unmapped for the rest of the match when a rollback resurrected the entity, since re-registration happens only at the end of a spawn. `Unregister` still removes the entry only if it is the same instance.
  - **Godot's `DestroyStale` compares `EntityRef.Version`, as Unity always has** — by Index alone a reused slot never produced a stale verdict, and the two adapters would destroy views at different times.

### Views — the right entity, the right pose

- **Snapshot interpolation, the live-frame check and the CSP `prev` endpoint all compare `EntityRef.Version` now.** `Frame.Has` and `GetReadOnly` forward `entity.Index` alone, so a recycled slot answers about the **new** occupant and reports success. Three silent consequences: a new view rendered the *old* occupant for the whole interpolation window, a stale view followed the *new* occupant, and the CSP lerp's `prev` endpoint slid a new view in from a stranger's position when a destroy and a create landed in the same tick (the free list is LIFO). One shared `Occupies(frame, entity)` replaces the four checks; a mismatch invalidates that frame and the existing fallbacks handle it. Godot mirrors it. Short-lived, high-churn entities reach slot reuse first.

- **A teleport is no longer smeared across a tick, on either render path.** (1) The snapshot interpolator now holds the near endpoint when the two window endpoints' `TransformComponent.TeleportTick` differ, putting the jump on the tick boundary. (2) The CSP path compares `TeleportTick` against the tick it renders, instead of relying on `param.Teleported`, which requires `EnableErrorCorrection` *and* a rollback in the same frame — an ordinary respawn is neither, so every configuration lerped through it; only a stamp greater than zero counts, since the field defaults to `0`. (3) The snap branch is CSP-only now: it was snapping snapshot views to the predicted pose, a render delay ahead. Godot had no snap branch and gained one.

- **`_interpolationTarget` offsets are written in world space, and cleared when a pooled view comes back.** The child offset is a world-space delta that was assigned to `localPosition`, so the world position came out off by the root's yaw. Separately, activating a pooled view reset the error-visual accumulator but not the child transform, so a reused view wore its previous life's offset — one frame normally, permanently under `DisablePositionUpdate`. Both paths now share one reset, which restores what the prefab authored on the child rather than zero. Nothing here sets an interpolation target, so this was latent. The field's docs state the cost: the target trails the root by the render delay, so picking and raycasts should target the mesh.

- **A view is spawned at its entity's pose, not the prefab's — or the previous tenant's.** `IEntityViewPool.Rent` takes a position and rotation and the default `CreateAsync` was not passing them. The same frame's first `ApplyTransform` usually hides it, but that line does not run under `DisableUpdate` and skips the position under `DisablePositionUpdate`, and the view then stays wrong for good. Neither flag is set anywhere here. Godot has it too, without an interface change: its `Rent` is synchronous and returns a node not yet in the tree.

- **A spectator owns no entity.** A spectator has no `LocalPlayerId`, the engine falls back to `0`, and `0` is a real player id — the one a P2P host holds — so spectating a P2P session put the host's entity on the CSP path while everything else was on the snapshot path: it ran ahead of the world and snapped on every rollback. The same comparison existed twice, in `GetViewFlags` (render) and `IsPredictedRender` (lifetime and binding), so fixing one alone would give a view bound as verified and flagged as predicted; they are one method now, with the spectator guard inside. An SD client whose `LocalPlayerId` is `0` still renders its own entity predicted.

### Error correction — wired where it was already advertised

- **`EnableErrorCorrection` does something in P2P now.** `CapturePreRollbackTransforms` decided "a rollback is about to run" by peeking at the pending verified queue, which only the SD client fills — so everywhere else the three error-correction functions did nothing, P2P worst of all, since every view there renders on the CSP path, the only path that applies the deltas. The rollback signal is now a call-site argument, because each mode expresses it differently. Capture runs after the tick loop and before the flush so this frame's motion does not leak into the delta; the clear runs before the resync early-return so a stale delta cannot re-accumulate up to the teleport threshold. The spectator's capture/compute are removed rather than revived — every spectator view takes the snapshot path, which skips deltas by design.

- **A FullState resync now feeds the view's error correction instead of jumping in one frame.** The capture/compute pair sits in `Update`, and a resync arrives on a transport callback that was never wrapped. The assumption that a resync is past the teleport threshold anyway is false — three induced SD resyncs jumped 4.6, 5.7 and 12.1 cm, nowhere near the 1 m threshold, because the FullState restores the authoritative pose and the jump is just the prediction error at that instant. Both handlers are wired (P2P and the SD client; bootstrap and late join have no local pose to diff against), and the deltas are parked and published right after the frame's `ClearErrorDeltas`. Three lifetime rules make the two sources compose: the frame's clear runs above every early return; a frame producing both a resync correction and a rollback delta adds them, where the second used to overwrite the first; and the pre-rollback baseline is consumed by the computation that reads it. The whole correction state is cleared by `Stop()` and by an SD late join.

- **The correction offset is applied on the frame that computed it, not the frame after.** The view read `param.ErrorVisual*` *before* ticking the smoother, so the frame a delta arrived on rendered the jump at full size and the next frame jumped back — one discontinuity turned into two. Reading now happens after the tick, which shrinks the seam rather than closing it: for a 0.3 m correction, ≈0.055 m left at 60fps instead of 0.30 m followed by 0.24 m back. Godot had the same ordering and the same fix, and there it also removes a leftover offset on teleport frames. The documented decay-to-zero time is corrected to ≈1.5 s.

- **A game that leaves `EnableErrorCorrection` off no longer pays for the view-side smoother.** Unity ran two dictionary lookups and a five-stage smoother per view per frame for a feature that is off by default; Godot had already gated it. The flag is read once per frame and shared by the three dependent spots, which straddle the transform write. The `TeleportTick` half of the teleport verdict stays outside the gate — that stamp is the game's. Dead accumulation stops on both adapters, since the snapshot path discards both offsets.

- **`SimulationConfigGuide` no longer prescribes a switch that does nothing on its own.** Three profile tables recommended `EnableErrorCorrection: true` as the answer to jitter, but the flag only arms the view-side smoother and the deltas it smooths exist only for entities the game marks with `ErrorCorrectionTargetComponent`. A new §1.1 states the three touches: the authority's config wins (an SD guest runs the server's value); the rule for marking is "can this render on the CSP path", which makes it pointless for a spectator and for an SD client's remote entities and correct for all of P2P; and the marker is transparent to the state hash but not to a FullState, so peers can disagree about who carries it while every sync check passes. The parameter table gained the row for the flag.

### Wiring a view layer — the silent failures

- **A prefab's `ViewFlags` survive the spawn — the factory's answer is merged, not assigned.** The factory can express only two of the sixteen combinations and its result was assigned wholesale, so any unrelated bit the prefab set was lost. A plain OR is not the fix either: a prefab turning on `EnableSnapshotInterpolation` would force the local player's entity onto the verified path, rendering it 5–7 ticks in the past. The composition is a mask — `(prefab & ~owned) | (factory & owned)` — with ownership declared by the new virtual `FactoryOwnedFlags`. Godot is unchanged: its `ViewFlags` carries no `[Export]`.

- **`EntityViewUpdater.Initialize` takes a factory and a pool, warns when the factory is missing, and reclaims the previous session.** Both were private `[SerializeField]`s with no code path to set them, and two places here used reflection to work around it. `null` means "leave as is", not "fall back to the serialized field", so a later argument-less call cannot undo an earlier injection. The pool lives in a separate non-serialized field, because Unity cannot serialize an interface — which is what makes the async-loading and Addressables-warmup pools `IEntityViewPool` documents actually wireable. A missing factory used to return early from the collect pass with nothing logged, leaving an empty screen as the only symptom of the most common first-wiring mistake. Re-initialising used to leave the previous session's views on screen drawing a stopped engine's last frame, with keys colliding with the new session's, so `Initialize` now begins with `Cleanup()` (idempotent) and reports what it reclaimed. Note that `EntityViewFactory.Attach` writes the engine and pool onto the ScriptableObject asset, so one updater owns one factory asset.

- **A view destroyed from outside no longer takes the updater down with it.** Every loop over the active views assumed its entries were alive, so a view destroyed externally threw out of the per-frame pass — and the teardown that would have cleaned it up was one of the loops that could not finish. Such an entry is now recognised, reported once, and reclaimed on the next reconcile. Godot mirrors it with `IsInstanceValid`.

- **A destroyed factory or pool reference is treated as missing everywhere, and a factory that refuses a spawn says so.** Unity's `==` knows an object has been destroyed; `??` and `?.` do not, and `Initialize` used both — so a Missing factory produced the "no factory assigned" warning and was then attached and used anyway, while every later check disagreed and rendered nothing. A factory returning `null` from `CreateAsync` — a legitimate "do not render this" — was silent while the updater re-dispatched the spawn every tick forever; it now warns once and names what to do instead.

- **`BindBehaviour`'s enum docs no longer claim the prefab value is a default the factory overrides.** On the updater path the factory's answer covers the whole enum and is assigned whole, unlike `ViewFlags`, where only the owned bits are.

### Configuration

- **`InterpolationDelayTicks` is validated to [1, 4] instead of [1, 3], and `SimulationConfigGuide` derives the value instead of suggesting one.** The render clock rides a sawtooth of one tick plus one render frame and the slack absorbing it is `(delay − 1)` ticks, so a clamp-free render needs `frameMs ≤ (delay − 2) × tickMs`. That makes 1 and 2 unusable at any tick rate, 3 sufficient for a 60fps frame at any tick interval of 17 ms or more, and 4 necessary at 16 ms. The old cap made a 60 Hz tick unsatisfiable — which is what both SD sample servers shipped — and the guide's own "+1" adjustments named values its own validation rejected. The genre tables, the `+1` notes and the console tick suggestion are corrected, and the formula is stated with the other key formulas.

- **A P2P host now fails to start on an invalid `SimulationConfig` instead of logging and continuing.** `KlothoEngine.Initialize` decides whether to fail fast from `IKlothoNetworkService.IsHost`, which is still `false` there for a P2P host — `CreateRoom` sets it, and `HostGame` calls that *after* the engine exists. So the one participant whose config every guest ends up running was the one that never validated it. `KlothoSessionFlow.StartHost` (and `StartHostAndListen`) now calls `Validate()` before building anything. No config here is affected.

- **Joining a session logs which `SimulationConfig` governs it.** A joining client runs the authority's config and its local asset chooses nothing but the role, so adjusting `TickIntervalMs` or `InterpolationDelayTicks` in the inspector produced neither an effect nor a warning. A field-by-field "your local value differs" warning is not possible today: on the join path the local config never reaches the engine.

### Diagnostics

- **The view's `no delta for 300 frames` warning is gone.** It asked whether the entity carried `ErrorCorrectionTargetComponent` but only armed after receiving at least one delta — and deltas exist only for entities that carry it, so the gate was already the answer. What it fired on was steady input, which the predictor gets right: one live SD session warned about an entity that had received 28 `[EC][Visual]` deltas. That question is session-wide and belongs to the engine, where `CapturePreRollbackTransforms` now detects it directly. The `[EC][Visual]` debug line stays.

- **The engine's "no correction target" warning needs eight consecutive empty rollbacks, not one.** It inspects the *pre*-rollback frame, and an SD client running `UsePrediction=false` learns about the spawn from the very rollback being captured — so the first rollback of an SD session sees a world with no characters in it, and both Brawler SD clients printed the warning at tick 12. A real misconfiguration stays empty for every rollback there will ever be; the count resets on any rollback that finds a target.

- **Dev-only guards now include `DEBUG`.** 46 blocks were gated `#if DEVELOPMENT_BUILD || UNITY_EDITOR`, which `dotnet` defines under *neither* configuration, so that code did not exist in a dotnet build at all. Adding `DEBUG` exposes 41 `Runtime/` blocks to a dotnet Debug build (Release unchanged) and makes them testable. `Tools/pack-godot-addon.sh` and `deploy-addon-to-samples.sh` take a `Debug` argument, since a Release addon compiles those diagnostics out. Inside such a block the log level gates the message but not what it is fed: an argument computed beforehand runs regardless — the SD prediction line was walking the whole command buffer that way and now asks the level first.

- **A stalled input chain no longer prints one WARN per tick.** `[ChainBreak]` throttled on the stalled tick, and the dominant case — a peer's input arriving one tick late — advances that tick every tick, so the guard never held (~80 lines for a 2 s warmup at `InputDelayTicks=0`, 25 ms tick). It now keys on **which players are missing**: one line immediately, one per second while the set is unchanged, an immediate line when it changes, and the swallowed count carried as `(+N suppressed since tick=M)`. The mask is computed without allocating.

- **The bootstrap FullState broadcast is stamped `FullStateKind.InitialState`, and a peer that already holds that state drops it quietly.** A peer present at game start built the identical snapshot itself, so dropping the host's copy is correct — but it was warned as an anomaly once per guest per session, which made `unexpectedFullStateDrop` mean nothing. Late joiners arrive with `_expectingFullState` set and are unaffected. The drop is also the one free chance to compare tick-0 state across peers, so a **hash mismatch is now an error**: it means the two sides diverged before the first tick, which no later desync report can attribute. The local tick-0 hash is taken once per session and cleared on `Stop()`.

### Breaking changes

- **`ViewFlags.UseCachedTransform` is removed, and `1 << 2` stays vacant.** The flag promised to "skip per-tick recalculation" and nothing read it — the view transform pipeline moved from per-tick to per-frame, so there is nothing left to skip. Source-breaking for anyone naming it; **wire- and asset-compatible**, because the bit is left empty. Do not renumber the remaining flags to reclaim it: `_viewFlags` is serialized as an int on the prefab, so pulling `EnableSnapshotInterpolation` down to `1 << 2` would change what an existing asset means. Removed from the Godot `ViewFlags` too.
- **`ErrorCorrectionSettings` loses seven fields it never used.** `MinRate`, `MaxRate`, `PosBlendStart`, `PosBlendEnd`, `PosTeleportDistance`, `RotTeleportDeg` and `SmoothingRate` are gone; `PosMinCorrection` and `RotMinCorrectionDeg` remain. The engine only ever read those two — the type is a delta filter, and everything the removed names describe belongs to the view's `ErrorVisualState`, where all seven existed **verbatim**, so raising one on the engine did nothing while an identically named knob did the work. Source-breaking for anyone assigning those fields; nothing else, as the struct carries no `[Serializable]` and appears in no asset, prefab or wire message. Nothing here ever assigned `IKlothoEngine.ErrorCorrectionSettings`, so the two live thresholds have always been their defaults.
- **`UpdatePositionParameter.DeltaTime` is removed.** Nothing read it, and it was not an extension point worth keeping: the value is `Time.deltaTime`, a global static, so an override reads it directly. There is no Godot counterpart to this struct — that adapter applies the transform inline.

### API additions

- **`EntityViewFactory.FactoryOwnedFlags`** (virtual, defaults to `EnableSnapshotInterpolation`) and **`ComposeViewFlags(prefabFlags, factoryFlags)`** — the ownership mask and the merge above. Override the property to claim another bit rather than bypassing the merge.
- **`EntityViewUpdater.Initialize(engine, factory = null, pool = null)`** — the five existing `Initialize(engine)` call sites compile unchanged.
- **`EntityViewFactory.IsPredictedRender(ownerId, hasOwner)`** — the single owner comparison behind both the render flags and the bind behaviour. The one-argument form stays as a `hasOwner: true` overload.
- **`EntityViewFactory.TryGetSpawnPose(frame, entity, out pos, out rot)`** (`protected static`, both adapters) — the pose the default spawn path applies, made reachable by an override that returns a view without calling base. Adopting a scene-placed object is why it exists.
- **`VerifiedFrameInterpolator.GetSnapshotPose(entity, engine)`** returning the new **`SnapshotPose`** (`Position`, `Rotation`, `BasePosition`, `BaseRotation`, `Occupied`, `Teleported`) — one query where the position and rotation helpers each did their own, halving the ring lookups per entity per frame and assembling the render clock once instead of four times. `InterpolatePosition` / `InterpolateRotation` remain as wrappers.

### Samples

- **Brawler's two config profiles now agree where they should.** The client asset moves to a 25 ms tick to match the server, and both move to `InterpolationDelayTicks: 3`. The two fields are coupled — the slack absorbing the render clock's sawtooth is `(delay − 1)` ticks while the sawtooth is one tick at any tick rate. Three live runs: 50 ms / delay 3, clamp engaged on 0.2–0.3% of frames; 25 ms / delay 2, 7.4–9.1%, held up to 231 ms; 25 ms / delay 3, one frame. `UsePrediction` and `SDInputLeadTicks` still differ between the two files on purpose.
- **The Godot P2P sample actually enables error correction.** It needed the flag on the game node *and* `ErrorCorrectionTargetComponent` on the spawned entities — the engine's new missing-target warning found the second. The zero input delay and pinned debug log level in it are a measurement stimulus, not a configuration to inherit.
- **Brawler's moving platform can be rendered by the standard pipeline.** Its view subclassed `EntityView` and then bypassed all of it — own binding fields, a hand-written lerp in a magic `LateUpdate` with the traps listed above — and never ran anyway, because the prefab was in no scene. The updater now adopts scene-placed views: the factory returns the scene instance instead of instantiating and deactivates instead of destroying, after which the view receives everything a spawned view does. Which scene object adopts which entity is fixed by name order rather than scene-scan order. `GameDevWorkflow` Step 7 documents the pattern and the five things that bite: the `Destroy` override is mandatory (the default hands the view to the pool, which destroys anything it did not lend); `TryGetBindBehaviour` and `GetViewFlags` must be overridden together (they are evaluated independently, so changing one gives a predicted lifetime with a verified render); the scene references are a runtime hand-off that must include inactive objects; view initialisation has to wait for the stage scene to load; and adoption can fail, since with fewer scene objects than entities the factory has to decide. The stage scenes still ship without a platform instance placed.
- **`SdSample` and `P2pSample` player views no longer override `OwnerMatches`.** Neither sample's entities carry `OwnerComponent` and the updater short-circuits to `true` without one, so those overrides never ran — the shape was being copied out of the one sample that legitimately needs it. One `OwnerMatches` override is left in the repository.

### Tooling

- **The code generator emits factory and warmup registrations in type-name order.** The compilation hands the emitters syntax-tree order, which differs per project for identical sources, so the two builds wrote the same registrations in different orders and a layout comparison read it as drift. Registration order carries no wire meaning, so the regenerated output is otherwise identical.
- **`run-all-tests.sh` fails when a suite did not run, and includes Release in the default run.** A suite that produced no result file vanished from the summary, so a run where Brawler EditMode failed to compile still printed "All passed" (the exit code was correct; the summary was not). The summary now derives which suites the run intended to produce and reports the missing ones with a non-zero exit; an empty run is a failure. The default was dotnet Debug alone, which compiles out everything behind `DEBUG` / `DEVELOPMENT_BUILD` / `UNITY_EDITOR` — 23 tests in the runtime suite differ between configurations and the Release side had never run. `--debug` restores the old behaviour at half the time, and `--no-build` now means "both configurations are already built", checking that up front and naming the one that is not.

### Docs

- **`Docs/ViewInterpolation.md` — a standalone view-interpolation guide, written for a first reader.** Everything this release touched was documented already, but spread across `GameDevAPI` §7, `GameDevWorkflow`, `FEATURES` and `SimulationConfigGuide`, in the order the engine needs rather than the order a game developer meets it. The new page takes the other order: why interpolation exists at all, the two render paths and who gets which, the render clock and how to choose `InterpolationDelayTicks`, the snapshot fallback ladder and the despawn grace, the one line of simulation code a teleport owes the view, error correction's three touches, and a symptom → cause → fix table. No new material — the details stay in the documents it points at. Indexed from the README table and from `Cookbook` §1.

## [0.9.2] - 2026-08-24

### `Frame.TryRead<T>` — the `Has` guard, moved into the signature

- **`if (frame.Has<T>(e)) { var c = frame.GetReadOnly<T>(e); … }` is now `if (frame.TryRead<T>(e, out var c))`.** The point is not the line count and not the saved lookup: `Get<T>`/`GetReadOnly<T>` are unchecked, and `Docs/ECS.md` §4 has always had to teach "guard with `Has<T>`" as something the caller remembers. `TryRead<T>` makes the guard part of the call, so the unchecked read is not reachable through it. An out-of-range index — a decoded, untrusted id, say — returns `false` instead of faulting, which bare `GetReadOnly<T>` does not.
- **`out` is `default` on `false`, and that is a promise.** The other `TryGet*` members on `Frame` deliberately leave it unspecified because reading `default(ReflectableView)` throws. `T` here is `unmanaged`, so there is nothing to dereference and no reason to withhold the guarantee; `TryRead(…) ? x : default` is a legitimate shape.
- **It copies out by value, so it is not the right call for every component.** A large component — a fixed-buffer struct such as an HFSM host, or `TransformComponent` at 96 bytes — is cheaper through `Has<T>` + `GetReadOnly<T>`, which hands back a `ref readonly` and copies nothing. In this repository that is not a corner case: of the 64 adjacent `Has`→`GetReadOnly` sites, 28 are on components of 64 bytes or more, `TransformComponent` in the view-interpolation path among them. There is deliberately no `ref`-returning variant — that case keeps the two-call idiom.
- **It is not a liveness check, and folding the two calls makes that easier to forget.** Like `Has<T>` it forwards `entity.Index` alone and never reads `entity.Version`, so a stale handle answers about whatever now occupies the slot. The `IsAlive` guard used to sit visibly between two lines; there is no longer a gap for it. `StaleEntityRefGuardTests` now pins `TryRead`'s version-blindness alongside `Has`'s, so the day either becomes version-aware the assert fails and the guards get revisited rather than silently kept. The `Docs/ECS.md` row for stale handles no longer says "safe by design" without saying what you have to call.
- **Existing call sites are left alone.** The API lands first; conversions happen when a file is touched for another reason, and only for the small components — the 28 large ones stay on `ref`.
- **Attribution.** The idea is [`xhocquet/Klotho@f2ca837c`](https://github.com/xhocquet/Klotho/commit/f2ca837cea870adef63ad2a8ffd5774f83a4a3f7) (both repositories are Apache-2.0). This implementation is written here rather than cherry-picked — the name, the `out` guarantee, the documentation and the tests are ours — so it is credited as **based on** that commit, not as a contribution carried across with its authorship.

## [0.9.1] - 2026-08-24

### The loop-mutation trap is now caught at runtime, in development builds

- **`Filter` watches the storage it walks.** Removing a component — or destroying an entity — from anything other than the entity `Next()` just handed out now throws `InvalidOperationException` on the following `Next()`, with the mechanism and the fix in the message. 0.9.0 said of this trap that *"`Docs/ECS.md` §5 has always warned about it and left it to the game"*; for the conditional case that is no longer true. The unconditional case is still better served by `[KlothoCleanup]`, which does not iterate at all.
- **Worth being precise about what the bug was, because it is not what it looks like.** The double visit is *not* a desync. Dense order is hash input — the per-type hash walks the dense array in dense order — and it is serialised raw, so every peer and every re-execution after a rollback restore reproduces exactly the same double visit. What you get is an effect applied twice, with no exception, no hash mismatch and no desync log. That is precisely why it needed a runtime check: nothing else in the engine was in a position to ask.
- **Release builds are untouched, structurally rather than by measurement.** `Check`/`Record` carry `[Conditional]` for `DEBUG`/`DEVELOPMENT_BUILD`/`UNITY_EDITOR`, so the C# compiler removes those call sites and their arguments. Construction goes through a generic factory whose body is empty outside those symbols, so the release build never materialises the watch handle either — there is no dead expression left for the JIT or IL2CPP to eliminate. The guard struct has no fields in release, which a test asserts in every configuration.
- **What it deliberately does not catch.** The check is count-based, so removals that a same-pass addition cancels out go unreported, and so does removing the current entity's component and re-adding it (which skips the entity swapped into the vacated slot and visits the current one twice). Counting is still the right signal: it is the only one that is not itself hashed state, where a version counter would have to live in the heap and would move `StorageLayout`, the state hash and the layout fingerprint. And because a multi-type filter walks whichever storage is smallest at construction, a quiet run means *this run* was clean, never that the code is. `Docs/ECS.md` §5 lists all four limits and the per-configuration coverage.
- **Attribution.** The guard was contributed as [`xhocquet/Klotho@7fae2083`](https://github.com/xhocquet/Klotho/commit/7fae20838ccc51456eb1f708837b44cb74d9f197) and is cherry-picked here with the original authorship intact (both repositories are Apache-2.0). Our follow-up commit reshapes the call sites, adds the storage/span pairing assert, and corrects two statements in the imported documentation — the desync claim above, and the description of the single-type `Filter<T1>` symptom, which raises `IndexOutOfRangeException` rather than reading a stale component.

## [0.9.0] - 2026-08-24

### Component signals fire now — the interfaces had everything except a caller

- **`ISignalOnComponentAdded<T>` / `ISignalOnComponentRemoved<T>` are wired to `Frame.Add<T>` / `Frame.Remove<T>`.** The interfaces, the routing (`SystemRunner.OnComponentAdded/OnComponentRemoved`) and even the determinism analyzer's coverage of listener bodies were already in place; nothing called them, so a game could implement one and watch nothing happen. `OnAdded` fires after the insert with a `ref` into the storage slot, so a listener can adjust what was just added; `OnRemoved` fires before the removal, by value, because after it the slot is gone.
- **A project with no listeners pays one field read.** The engine keeps a per-typeId mask built from the interfaces each system declares — read via `GetInterfaces()`, never `MakeGenericType`, so nothing asks the runtime to materialize a generic instantiation (AOT-safe). The mask is OR-ed in at `AddSystem` time rather than lazily: the entry list is append-only, so the bits only ever turn on, and a listener registered late is visible immediately instead of at the next tick. The one axis that can move underneath it — a recomputed component registry — is compared at tick boundaries, not on the `Add` path, which stays a single check. **What the mask does not buy**: once a type has a listener, each `Add` of it still walks the system list to find the implementers.
- **The masks and the sink live only on the executing frame.** `EcsSimulation.Initialize` hands them to the live frame and `Frame.CopyFrom` does not copy them, so ring slots and the sync-test buffer — state containers that never run systems — stay silent by construction.
- **A listener for an unregistered component type is skipped, not an error.** Test doubles routinely declare `ISignalOnComponentAdded<SomeLocalStruct>` where the struct carries no `[KlothoComponent]`; there is no typeId to key a mask bit on, and failing registration over it would break existing fixtures.
- **Destroying an entity now reports its components.** `DestroyEntity` fires `OnRemoved` for every component the entity held, in ascending typeId order, and — this is a deliberate reorder — *before* `IEntityDestroyedSystem`, so a listener reads "these components are going away" then "this entity is going away". `Entities.Destroy` stays last, so `IsAlive` is true in every listener; the removals, however, are interleaved with the signals, each component going immediately after its own `OnRemoved`, so a listener reads only the higher-typeId components and `IEntityDestroyedSystem` reads none. That last part is a behavioural change and is listed under Breaking changes below. Nothing in this repository observed the old order: no production system implements the entity-lifecycle interfaces. The destroy path needs no generic parameter, so the per-typeId dispatch closes over `T` at registration the way the clear dispatch does — and it is not a thin wrapper, because the value has to be read out of the slot before the removal.
- **A throwing listener propagates, and the entity is left half-destroyed.** That is accepted rather than handled: nothing in the engine or the server catches a tick exception (the one `catch` there is protects `OnFrameBoundary` subscribers), so there is no execution left to observe the partial state, and capture-then-complete machinery would be complexity for a state nobody reads. A test pins the policy so the next reader does not have to re-derive it.
- **The `[KlothoCleanup]` clear reports its components too.** A one-tick marker that disappears silently was the one pairing this feature most obviously invited and most obviously failed at: `[KlothoCleanup]` plus a reaction to it. The clear pass now fires `OnRemoved` per carrying entity, in dense order, before the storage is emptied. The cost is visible and bounded: a cleanup type nobody listens to is still emptied by one dispatch call (O(sparse)); one with a listener is walked entity by entity (O(n)). Only the types with listeners pay.
- **Verified in a live 2-player match** with a temporary probe listener (since no sample registers one): all four paths fired on both peers — add at spawn, explicit remove when knockback decayed, remove-on-destroy when an item expired, and the cleanup clear every tick. The run also put a number on rule 1: the dedicated server executed each tick once, the client **~10 times** on average, and the probe's frame-external counters diverged by exactly that factor while the state hash stayed matched throughout. A listener that keeps state outside the frame is not off by 2×; it is off by however many times the client re-runs the tick.
- **`SystemRunner.Signal<TSignal>` is documented as the separate thing it is.** It was easy to mistake for the delivery mechanism of the component signals — it is not: `ISignalOnComponentAdded/Removed` deliberately do not derive from `ISignal`, so that broadcast cannot dispatch them, and its invocation delegate allocates per call, which rules it out for per-tick paths. It stays (public, and `FEATURES.md` advertises it) with those two facts in its XML docs, and the feature list no longer lumps the two mechanisms into one line.
- **Five rules are now documented** (`Docs/ECS.md` §6): signals are not events and fire again on every resim; a listener must not add or remove components (a swap-back would move the slot its `ref` points at); destroy fires per component, before the entity signal, and each removal lands immediately after its own signal; the `[KlothoCleanup]` clear fires them per entity before emptying the storage, which is where the O(n) cost shows up; and a throwing listener propagates.

### `[KlothoCleanup]` — one-tick components are the engine's job now

- **A component that must live exactly one tick is now a declaration, not a system.** `[KlothoCleanup(CleanupMode.RemoveComponent)]` empties the component's storage at the end of every tick; `CleanupMode.DestroyEntity` destroys the carrier instead. The pass runs after all systems and before the tick advances, so the cleaned state is what gets hashed and snapshotted and rollback/resim reproduce it exactly. Nothing is generated — the mode travels as registry metadata and the engine reads it — so there is no new system to register and no ordering question.
- **This removes a trap rather than saving typing.** Removing a component inside a loop over that same component mutates the dense array under the cursor, and removing one from a *different* entity is worse: the tail entity moves into the vacated slot ahead of the cursor and gets processed twice. `Docs/ECS.md` §5 has always warned about it and left it to the game; for the unconditional case the warning is now unnecessary. `RemoveComponent` does not even iterate — it clears the storage through the existing type-erased dispatch, so cost is O(sparse) per type. `DestroyEntity` collects into a pre-allocated per-simulation buffer and checks `IsAlive` before each destroy, so two markers on one entity destroy it once.
- **The mode is a determinism input, so it is part of the layout fingerprint.** Two builds that disagree about a component's cleanup mode produce different state from tick 0 while looking identical to every existing check. Folding the mode in means the ready exchange shipped above catches it — and because the difference is *inside* matching assemblies, the mismatch error now says so: it prints `cleanup=` next to `types=` and explains that when the type counts agree, neither matching assemblies nor pruning is the fix.
- **Three analyzer rules.** `KLSG_ECS007` (warning) flags cleanup on a `[KlothoCoreComponent]` — pruning exemption and lifetime are orthogonal axes, so the combination is suspicious, not illegal. `KLSG_ECS008` (error) rejects `DestroyEntity` on a `[KlothoSingletonComponent]`, whose carrier may hold other components. `KLSG_ECS009` (error) rejects an undefined `CleanupMode` value, which would otherwise emit as a raw cast and be ignored at runtime — attribute present, nothing cleaned up, no warning.
- **Perf reporting gained two builtin slots** (`(builtin) CleanupClear` / `(builtin) CleanupDestroy`), kept separate because clearing is nearly free while destroying is entities × components. The slot indices are fixed constants, so they cannot be bound conditionally; instead the report now omits **any** row that never executed — which keeps these two out of a project that declares no cleanup types, and a registered-but-never-run system out of every report.

### Setup validation — a build mismatch is caught before the first tick, not by a desync

- **The ready exchange now carries two setup fingerprints, so a cold-start P2P match compares builds before it starts.** The engine already had the values — a component-registry layout fingerprint and a static-environment one — but only compared them when a full state was delivered, which a match that starts everyone at tick 0 never does. `PlayerReadyMessage` now carries both, and because the host relays a ready verbatim every peer ends up comparing against every other. A **layout** difference means the registered component-type set differs, which is state-hash input: those peers would diverge from tick 0, so the side holding transport control (dedicated server, P2P host) refuses the peer with a reason, and a peer without it leaves the match. An **environment** difference (colliders, navmesh, the game's own fingerprint slot) is outside the state hash, so it stays a warning — and it is compared only before the match runs, because runtime rebakes move it legitimately.
- **One peer deliberately compares nothing: the server-driven client.** The server relays other clients' ready verbatim, so this client holds *their* fingerprints and never the server's — the server has no local player and sends no ready. Comparing client-to-client would either stay silent when both differ from the server but agree with each other, or make both sides report without either knowing which one matches the authority. The server is the judge; a client learns its own verdict from the reject reason, or later from the initial full-state comparison.
- **The refusal explains itself.** The error names both sanctioned fixes — load the same assembly set on both sides, or prune the difference via `SetRuntimePrunedComponentTypeIds` (a pruned type leaves the layout, so the fingerprints then match) — and says that pruning is an authority-side action, because the prune set is host/server authoritative and a guest cannot fix it alone. `KlothoSessionSetup.AllowLayoutMismatch` (default `false`) downgrades the refusal to a log for development; it lives on the setup rather than in `ISimulationConfig` because a guest runs the config it received over the wire, which would leave the flag stuck at its default on exactly the peer that needs it off.
- **Spectators are covered from both directions now.** A spectator receiving a full state runs the same static-environment check the players have always run (it was simply never called there), and because it also receives every player's ready it detects a layout mismatch of its own for free. The full-state check is placed after the state is applied but before the buffered ticks drain — draining executes commands that can rebake the navmesh, which would compare this peer's fingerprint against a snapshot the sender took earlier and report a mismatch that is not one.
- **Splitting the fold changed no value.** The combined static fingerprint the full-state path has always sent is still `layout ^ environment`, bit for bit, and the `0` → `1` sentinel normalization still happens in exactly one place. The two new halves are raw, so a peer with no environment source at all reports `0` and receivers skip it — the same "not provided" contract the combined value already had.

### Perf report — systems can be grouped, and the totals say what they leave out

- **`AddSystem(sys, phase, group: "combat")` labels a system in the per-system perf report.** Diagnostic only: it is not a sort key (execution order is still phase, then registration order), never reaches the frame, the state hash, or the wire, and — unlike a `[KlothoCleanup]` mode — is deliberately **not** folded into the layout fingerprint, so peers that label their systems differently still play together. Unlabelled registration leaves the report byte-identical to before.
- **The label is stored as its own field and only prepended for display.** The stat keeps the bare type name (so name-based lookups and existing assertions are untouched) while the report prints `combat/KnockbackSystem` — which is what makes two systems sharing a short type name tellable apart. The engine and Brawler both ship a `CombatSystem`, and until now those two rows were indistinguishable.
- **Group totals, with the columns that cannot be summed left blank.** A `= combat` row is appended after the per-system rows — the body keeps execution order, because those rows are a pipeline and not a ranking. Only additive columns are filled: `peak us`/`peak mem` are omitted because each system's peak happened on its own tick, so neither their max nor their sum is "what this group cost in one tick", and `updates` is omitted because summing it would just report systems × ticks. `avg us` is recomputed from the group's steady sums. The builtin passes form an implicit `(builtin)` group so the totals add up to the report's own total, but on their own they never conjure a totals section into a report that had none. A footnote states the limit that remains: command systems are not measured at all, so the totals are not the whole tick.

### Editor — fixed strings read as text again, and the collider exporter says what it leaves out

- **`FixedString32`/`FixedString64` are `[Primitive]`.** Without the marker the entity-component window recursed into their public fields and showed `Bytes (fixed, no reader registered)` plus a `Length` row, so a name or label field was the one thing you could not read in the inspector. The marker makes the window print `ToString()` on one line, which those types already implement.
- The attribute's own summary claimed it was "treated as primitive types by the source generator" — **the generator never reads it**. Its only consumer is the editor's reflection cache, which is why adding it is display-only: serialization, hashing, and the wire are untouched. The doc comment now says that, so the next assessment of "is this safe to add?" does not have to re-derive it.
- **The export window now lists the colliders it will NOT export.** Two ways a collider silently missed the export: it carried neither `FPStatic` nor `FPTrigger`, or it carried a tag but its GameObject was inactive — `FindGameObjectsWithTag` returns only active objects, so the tag alone was never enough. Both are now counted in the window and listed in a warning, and the same lists are logged on export. The collection path that produces the exported bytes is untouched: it decides collider ids from enumeration order, so the export stays byte-identical.
- **The audit is cached, refreshed deliberately, and holds names rather than objects.** A full `Collider` sweep must not run per repaint, so the counts are cached and re-taken on window focus or from a new `Rescan` button, and opening, closing or creating a scene drops them — showing the previous scene's numbers is worse than showing none. Names are stored instead of `GameObject` references because the audit only ever renders text, and a reference held across a scene change made the window throw `MissingReferenceException` out of `OnGUI`.

### Docs — a way in that is not a tutorial, and a rule `[KlothoCleanup]` made load-bearing

- **`Docs/Cookbook.md`**: a task-to-entry-point index, and a row in the README's document table. The linear paths already existed (`GameDevWorkflow` walks Step 1→7, the Quick Starts walk a 5-step setup); what was missing was the other axis — 26 documents and no way to get from *"how do I do knockback"* to the file that answers it. Nothing in it is new material: every row points at an existing document section or a line of the Brawler sample.
- **Four recipes**, chosen because they come up early and are easy to get subtly wrong: spawning a projectile (assembled from prototype + lifetime + destroy, since the sample has no projectile), knockback (the sample has it end to end — the recipe is a pointer), firing a one-shot effect exactly once (`ISyncEventSystem`, *not* a component signal — a client re-runs a tick ~10 times), and deterministic nearest-enemy selection. The last one documents something the sample does that is easy to miss: its explicit index tie-break is not a desync fix — dense order is already deterministic — it stops the pick from depending on where candidates currently sit in the dense array, which is what keeps a bot from changing its mind when an unrelated entity is removed.
- **`DesyncDiagnostics.md` gained a §0 symptom table.** The guide was already thorough (funnel, log reading, verdict, degradation-is-normal, workflow, before-the-first-tick); what it lacked was an entry from *what you actually see*. Two of its rows are for failures that produce **no log line at all** — frame-external state updated per execution, and a derived cache that is in neither the snapshot nor the hash, so a stale one passes every check.
- **`Docs/ECS.md` §7 now lists every path that replaces a frame's contents.** `ISnapshotParticipant` covers state a system *owns*; a cache *derived* from the frame (a value→entity index, a "changed this tick" list) is a different problem, and `Add`/`Remove`/`DestroyEntity` are not the only paths that invalidate one. The list is `CopyFrom` (which runs **every tick** via `SaveFrame`, and which rollback restore is made of, so one O(1) hook there covers rollback too), `Clear`, `DeserializeFrom`, and — new with this release — **`RunCleanupClear`**, whose bulk pass clears storages through the type-erased dispatch and never calls `Frame.Remove<T>`.
- **The general rule is stated once**: maintaining derived state by hooking the per-entity paths breaks silently every time a bulk path is added. `RunCleanupClear` is the example, and it is the awkward kind — it *does* fire `ISignalOnComponentRemoved<T>`, so a listener sees the components go, while a cache hooked on `Frame.Remove<T>` never hears about them. The failure mode is spelled out too: a derived cache is in neither the snapshot nor `CalculateHash`, so a stale one passes every hash check and every peer goes stale identically; nothing reports a desync and the only symptom is a query returning the wrong entity.

### Breaking changes

- **`IEntityDestroyedSystem` no longer sees the dying entity's components.** `DestroyEntity` now removes them before invoking the callback, so `Has<T>` returns `false` and `Get<T>` throws `IndexOutOfRangeException` inside `OnEntityDestroyed` (`IsAlive` is still `true`). The same applies within the `OnRemoved` cascade for any component with a lower typeId than the one being reported. A listener that needs component data must read it from the `OnRemoved` value it is handed, or cache it into a component the destroy path reports later.
- **`PlayerReadyMessage` gained two fields** (`LayoutFingerprint`, `EnvironmentFingerprint`), appended after the existing ones. Peers must run matching builds — a build without the fields sends a shorter payload that a build with them rejects as malformed and disconnects. Games that isolate builds by transport connection key should bump it.
- **The layout fingerprint's value changed for every build** — the per-type fold now includes the cleanup mode (`CleanupMode.None` for every existing component). Nothing in the repository pins the value, and the state hash is unaffected, but peers still have to run matching builds, and the prebuilt engine DLL shipped with the Godot samples must be rebuilt to agree with a source build. `ComponentStorageRegistry.Register<T>` gained a trailing optional `cleanup` parameter for the same feature: generated registration code recompiles against it, a precompiled caller does not.
- **`AbortReason` gained `LayoutMismatch`** (appended) and **`JoinFailReason` gained `LayoutMismatch`** (enum 18, disconnect-payload wire code 12).

### API additions

- **`KlothoCleanupAttribute` and `CleanupMode` are new** — `[KlothoCleanup(CleanupMode.RemoveComponent)]` empties the storage at the end of every tick, `CleanupMode.DestroyEntity` destroys the carrier, and `CleanupMode.None` (0) is where every existing component lands. `ComponentStorageRegistry.GetCleanupMode(typeId)` and `CleanupTypeCount` read the metadata back.
- **`KlothoEngine` gained the ready-path setup check** — `CheckReadyFingerprints(playerId, remoteLayout, remoteEnvironment, compareEnvironment)`, returning the new **`ReadyFingerprintVerdict`** (`Ok`, `LayoutMismatch`), plus **`GetLocalLayoutFingerprint()`** and **`GetLocalEnvironmentFingerprint()`** as the two halves the existing `GetLocalStaticFingerprint()` folds together. `AllowLayoutMismatch` is the per-peer dev gate.
- **`KlothoSessionSetup.AllowLayoutMismatch` and `SpectatorSessionSetup.AllowLayoutMismatch` are new**, both defaulting to `false` (refuse).
- **`AddSystem` gained an optional `group` label** on `EcsSimulation` and `SystemRunner`, and `SystemPerfMonitor.Bind` gained an optional parallel `groups` span read back through `SystemPerfStat.Group`. Diagnostic only, and omitting it changes nothing.
- **`FixedString32` / `FixedString64` are `[Primitive]`** — display-only, so serialization, hashing and the wire are unaffected; `PrimitiveAttribute`'s own summary now says the same.

### Samples

- **Brawler labels 17 of its 18 system registrations** (`engine` / `move` / `combat` / `world` / `nav`) with **no change to registration order**. The eighteenth is its `ICommandSystem`, left unlabelled on purpose — command systems are not instrumented, so a label would only widen the report's first column for a row that never appears. Labels are `const` because the report groups by exact string: `"combat"` and `"Combat"` are two groups, since nothing beyond trimming is validated.
- **`PlayerIdentityInvariantTests` pins an invariant nothing enforced.** A spawn writes the same player id into `OwnerComponent.OwnerId`, `CharacterComponent.PlayerId` and `SpawnMarkerComponent.PlayerId`, and three different lookups key off three different copies (the command system scans `OwnerId`, the session callbacks scan `CharacterComponent.PlayerId`, `RespawnSystem` scans the marker). A divergence would not surface as a desync — the copies are all hashed, so every peer goes wrong the same way — leaving a lookup silently resolving to a different entity than its sibling. The tests drive the real spawn command through the real system and assert that the three copies agree and that both key paths resolve to the same entity. A third case pins a *stronger* neighbouring guarantee that lookups lean on — every entity carrying `OwnerComponent` also carries `Character`, `Transform` and `PhysicsBody`. That one is structural rather than conventional (the four character prototypes each add all four components, nothing anywhere removes them, and Brawler declares no cleanup types), and it is worth a test because the failure mode is a crash: `ComponentStorageFlat.Get` is an unchecked `ComponentsSpan[SparseSpan[i]]`, so reading a component an entity lacks indexes a span with -1.
- **The Godot addon and the three Godot samples are redeployed** (`GodotP2pSample`, `GodotPolySample`, `GodotSdSample`) with a rebuilt runtime and code generator, and the Unity package's prebuilt analyzer alongside them. Not housekeeping this time: the prebuilt runtime computes the layout fingerprint, so a stale copy would be refused outright by the ready check against a source build.

> Guides: [ECS.md §6](Docs/ECS.md#6-writing-systems) for the component-signal rules, [§3](Docs/ECS.md#3-defining-a-component) for `[KlothoCleanup]`, and [§7](Docs/ECS.md#7-snapshots-rollback--hashing) for state derived from the frame; [Cookbook.md](Docs/Cookbook.md) for the task index and [DesyncDiagnostics.md](Docs/DesyncDiagnostics.md#0-symptom-lookup) for the new symptom table.

## [0.8.2] - 2026-08-21

### Navigation — a building may sit flush against a wall, and a wall of buildings may close a corridor

- **Placement rules gained a boundary policy, and the new `Touch` setting lets a building sit flush against the edge of the walkable region.** Until now *any* contact with the walkable boundary refused the placement — a shared edge, a shared corner, even a collinear overlap — because a footprint touching the boundary used to carve nothing at all. The carving now handles a footprint edge that coincides with the boundary exactly, so a flush placement cuts precisely its own footprint (the carved area matches the expanded footprint bit for bit), and only an actual crossing of the wall is still refused. The default is the historical `Reject`, so nothing changes until a game opts in; and it is deliberately a separate switch from building-to-building contact, because "buildings may pack against each other" and "buildings may lean on walls" are choices a game can want independently.
- **Which means a player can wall a corridor shut.** A chain of flush buildings across a passage splits the walkable region in two, and paths from one side to the other simply fail — the tower-defense move that a "never touch the wall" rule made impossible. An agent trapped on the wrong side does not spin in a retry loop: its path request fails cleanly and stays failed until the map opens again.
- **Two refusals guard the corners this opens up.** The "is this spot inside the region" probe moved from a footprint corner to the footprint's centre, because a sealing placement can have every corner sitting exactly on the boundary; when even the centre lands exactly on a boundary edge — for a rectangle, only when a boundary chord runs corner to corner — inside-or-outside is genuinely undefined, and the placement is refused with its own reason rather than guessed. And a flush footprint large enough to cover the *entire* walkable region is refused as leaving no walkable region — a case the default policy could never reach, now guarded so the player sees a refusal instead of every agent losing the ground under it.

### Navigation — or hang past the wall, at any angle

- **The third policy, `ClipOverlap`, accepts a building that overhangs the wall and carves only the part that is actually on the map.** `Touch` can seal a corridor only where the wall offers a grid position to sit flush against — a wall at an odd angle has none, so no legal placement quite reaches it and a sliver of walkable always survives. Under `ClipOverlap` the footprint is first clipped against the walkable boundary and the clipped shape is what gets carved, so one building dropped across a diagonal passage closes it, whatever the angle. Everything `Touch` accepts still carves bit-identically — the clipping only engages when the footprint actually crosses a wall.
- **The new ways a placement can be refused are all deterministic, and all explainable to the player.** A footprint entirely off the map "clips to nothing"; a footprint that grazes a wall so lightly that the walkable sliver at the crossing is thinner than about 4 mm has no room for a clipped corner to land; a clip that would slice the footprint's on-map part into several separate pieces, and a corner landing exactly on the boundary while the footprint also crosses it, are refused rather than carved wrong. Each comes back as its own reason, so a placement UI can distinguish "nudge it a little" from "that shape does not fit here".
- **The single-ghost preview answers under this policy too, so a placement UI can follow the cursor.** `TryValidateOne` runs the clip stage itself and reaches the same verdict a rebake would — no full-list preview, no building list. It costs more than under the other policies, because answering means actually building the clip rings: **0.23 ms with 4 buildings already down and 0.61 ms with 32** on a 22k-triangle stage. That is a per-frame budget either way, but unlike the other policies the time grows with what is already on the map, so a stage that ends a match with hundreds of buildings is worth measuring. **Allocation does not grow — no preview allocates anything in steady state**, whatever the policy, so following the cursor every frame costs the collector nothing. The refusal it reports names the *ghost*, not a neighbour — when a ghost's clipped shape merges with a building already down, the merged group is identified internally by the older building, and reporting that would tell the player the wrong thing. One verdict stays out of reach of any preview: *nothing walkable was left* is only discovered while the ground is being cut, so a footprint large enough to cover the whole region can show green and still be refused — under the historical `Reject` policy that could never happen, and under these two it can.
- **One V1 limit remains, and it is loud rather than silent.** A rebake that actually clips a footprint skips the incremental patch and rebuilds the whole mesh: slower, never wrong. A placement that does *not* overhang a wall is unaffected — it carves its plain footprint, which is byte-identical to what `Touch` carves, and it reuses the previous mesh exactly as `Touch` does, so turning the policy on costs nothing until a building really hangs over an edge.

### Fixes

- **A development-build check no longer trips on placements the validator has always accepted.** The DEBUG-only pipeline verification asserted on *approximate* T-junctions — any vertex within 2 mm of another edge — but the default rules have always allowed two buildings one or two grid steps apart, which lands inside that tolerance: the placement is accepted, the mesh is correct, and the development build dies anyway. The check now asserts only on *exact* T-junctions on the placement grid, which genuinely cannot occur in valid output — so when it fires it means real misuse, never a tight-but-legal placement. Release builds never ran the check and are unchanged.

### API additions

- **`FPBuildingPlacementRules` gained `BoundaryPolicy`, with a constructor that takes it** — `FPBoundaryPlacementPolicy` is `Reject` (0, the historical behaviour), `Touch` (1) and `ClipOverlap` (2). The values are append-only and carry no ordering; existing rules and `default` land on `Reject`, unchanged.
- **`FPBuildingRejection` gained five reasons, appended** — `ProbeOnBoundaryRing` (6), reachable under the contact policies, and the four `ClipOverlap`-only ones: `ExactBoundaryContact` (7), `ClipCandidateMissing` (8), `ClipSplitsWalkableRegion` (9) and `ClipRunsInterleave` (10).
- **`FPInt128.DivRem` is new** — an exact, deterministic truncated 128÷64 division with `long.DivRem` semantics, added for placing the clip walk's intersection points; it is the single division in the whole rebaker.

### Samples

- **Brawler builds under `ClipOverlap`, so its buildings may straddle walls.** The policy lives inside the deterministic placement rules every peer must agree on, so the client and the dedicated server must be built together; and a recording from an earlier build replays identically unless it contains a boundary placement that was refused *then* — those are accepted now, and only those diverge. The switch was confirmed in a live client-server match with the environment fingerprints agreeing throughout.

> Guide: [Runtime NavMesh Rebake](Docs/Navigation.Rebake.md) — the boundary policies and what each refuses, [§4.6](Docs/Navigation.Rebake.md#46-showing-the-player-before-they-click) for the preview and its per-policy cost, and every cost figure in §8 re-measured on the current runtime.

## [0.8.1] - 2026-08-18

### Navigation — the rebake installs itself, and a rollback cannot leave it behind

- **Placing a building no longer means installing the new NavMesh by hand.** Register `FPNavMeshRebakeDriver` as a system and every tick it works out which buildings belong in the mesh — from the frame's own data — and makes sure that mesh is the one the agents are standing on. This is the part a rollback game could not get right on its own: a placement handled on a *predicted* tick used to install the mesh right there, and when the rollback rewound the frame, nothing rewound the mesh with it. Every re-executed tick then ran against a NavMesh its own frame disagreed with, and since the state hash covers components and not the mesh, no peer reported it. Re-deriving the install instead of treating it as an event collapses four situations into one: running forward, re-executing after a rollback, waking up on a full state, and replaying a recording. A game supplies two small pieces — where its placements live in frame state, and how to install a mesh — around seventy lines for a new game.
- **The engine does the rest of the wiring.** It finds the registered driver when it initializes, then paces the work once per frame and re-establishes the mesh at the two moments a per-tick rule cannot cover: right after the world is created, and immediately after a received full state is applied. A game that used to subscribe to the frame hook by hand is simply told someone else is already pacing, so old wiring steps aside on its own. A failure inside a slice is contained and counted instead of taking the tick down with it.
- **Installing the mesh and reseeding the agents are two calls, and only one of them may ever be skipped.** Installing is derived state — skipping it when the right mesh is already in place is fine. Reseeding writes hashed frame state, so *every* execution of a tick must do it, including a re-execution that found the mesh already installed. Fusing the two hides the reseed behind a peer-local comparison that does not roll back, which desyncs quietly. `FPNavAgentInstaller` packages the pair as two calls for exactly that reason, and re-collects the agent set on both.
- **Deciding whether a placement command is legal is now the engine's job too.** `FPNavMeshPlacementValidator` builds the current placement set from frame state, hands out the next placement number, and answers "does this set bake, with the new building added?" — the same verdict on every peer, from the same data. The trial mesh it produces is deliberately thrown away: the tick that accepted the command may be a prediction, so the mesh must be built again on the tick the building actually appears.
- **A predicting client crosses the same placement tick more than once, so the driver keeps two meshes live.** It arrives at the boundary, rolls back, and arrives again — wanting one of two meshes each time. Holding both turned 147 installs on a live match into 8 rebakes instead of 128, which is the fewest the building sets allow. The cost is a second set of work buffers, about 26.6 MB on a 205,000-triangle stage and nothing worth measuring on a small one; `slotCount: 1` turns it off.
- **A game that rebakes but has not wired the two cross-check values is now told once, at startup.** Neither the mesh nor the shape table it was carved from is part of the state hash, and both hooks are optional — so forgetting one looked exactly like a game that has nothing to fold, on both peers. It is a warning, not an error (nothing has diverged; what is missing is the net that would report it if it did), and only games that actually rebake see it.

### Navigation — a placement no longer costs one expensive frame

- **A rebake can be spread over the frames between a placement and the tick it takes effect on, which cuts the worst single frame from 9.33 ms to 2.13 ms on a 204,800-triangle stage.** The result is byte-identical however many pieces it was done in, so no two peers need to agree on the pacing. If the pieces do not finish in time, the effective tick completes the remainder on the spot — the same thing that happened before slicing existed, so forgetting to pace it is slow, never wrong. The budget is a constructor argument and peer-local, defaulting to 20,000 work units per frame, which is what lets a phone and a PC use different values.
- **Two smaller wins came with it.** Ordering the boundary data during extraction is a radix sort now (2.49 ms → 1.04 ms), and the patch path no longer scans its own output for degenerate triangles in release builds — the triangulation cannot produce them, and development builds keep the check as an assertion.

### Dedicated server — one bad minute no longer condemns a room

- **A room's straggler count is now a sliding window over the last 64 dispatched cycles, and force-close happens at 32 of them.** It used to be a lifetime total that only ever went up, so a room that hit a rough patch early carried it for the rest of its life and eventually got closed while running perfectly. Cycles a room completes on time now push the old ones out.
- **A cycle whose own time budget collapsed is not blamed on the rooms.** When the earlier stage of a server tick overruns and leaves the rooms a couple of milliseconds, their failing to finish says nothing about them. Those cycles are excluded from the count and reported once for the whole cycle, so the log names the real cause instead of listing rooms.

### Breaking changes

- **`Room.StragglerCount` is read-only and now means "in the last 64 dispatched cycles", not "ever".** `MarkStraggler()` takes a flag saying whether this cycle should count toward overload, and `NoteCleanCycle()` is new. Only a host that drove those members itself is affected.

### API additions

- **`FPNavMeshRebakeDriver` is new** — register it as a system and it owns the install: `SetSnapshot`, `Update`, `CorrectNow`, `AdvanceSlice`, plus peer-local counters (`CacheHits` / `CacheMisses` / `SlicedFrames` / `BoundaryFinishes` / `TaskInstalls` / `RebuildInstalls` / `Corrections` / `Reseeds` / `SliceFaults`) that are the only way to see work the mesh cannot show. The two seams a game implements are **`IFPNavMeshPlacementSource`** and **`IFPNavMeshInstaller`**, over **`FPNavMeshTimedPlacement`** (a placement plus the ticks it appears and disappears on).
- **`FPNavMeshPlacementValidator` is new** — `Survey`, `NextSequence`, `TryPreview` (a removal) and `TryPreviewWith` (a placement), for validating a command against frame state.
- **`FPNavAgentInstaller` is new** — `Swap`, `Reseed` and `Collect`, the install-and-reseed pair as separate calls.
- **`FPNavMeshRebaker.TryPreviewPlacements` is new** — asks whether a whole set bakes and hands back no mesh on purpose; **`TryBeginRebake` / `TryBeginRebakePlacements`** return a resumable **`FPNavMeshRebakeTask`** (`Step`, `Result`, `Install`, `Discard`), and **`context.DiscardProduced()`** forgets an output instead of installing it.
- **`KlothoEngine.OnFrameBoundary` is new** — fires exactly once per update in every mode, for peer-local work that is paced by frames rather than ticks. It must not touch simulation state; the engine uses it for the driver.

### Samples

- **Brawler's building code is now a thin adapter over the engine's driver and validator**, and its command path accepts or refuses a placement through the shared verdict rather than its own copy. Its buildings carry the tick they take effect on, so a placement announced now appears on the same tick for everyone.
- **The Godot addon and samples are redeployed** with the updated runtime.

> Guides: [Runtime NavMesh Rebake §6](Docs/Navigation.Rebake.md#6-placing-from-a-command-stream) for placing from a command stream, and [SimulationConfigGuide §4.4](Docs/SimulationConfigGuide.md#44-per-device-knobs-that-are-not-in-simulationconfig) for the slice budget as a per-device value.

## [0.8.0] - 2026-08-14

### Navigation — the NavMesh changes during the match

- **A player can put a building down mid-match and the NavMesh changes to match — deterministically, on every peer, with no pre-authored mesh variants.** The rebaker cuts each footprint out of the walkable region and re-triangulates what is left, so the ground around the building stays walkable. Every step is exact integer arithmetic — orientation and in-circle predicates over a 1/1024-metre placement grid, feeding a from-scratch constrained Delaunay triangulation — so Unity, Godot and the .NET server carve the same mesh bit for bit from the same command. Two simpler approaches don't work, and it is worth knowing why: flagging the covered triangles unwalkable closes paths that are still mostly clear (a single NavMesh triangle can span a whole corridor), and re-running the engine's own floating-point baker gives different machines slightly different meshes.
- **The rebake *is* the validation, and a placement UI can ask it before the player commits.** A refusal comes back as a return value, not an exception: it names the reason and the buildings involved — too close once the agent radius is added, reaching the edge of the walkable region, not on the mesh at all, or swallowing a baked hole — and every peer reaches the same verdict on the same input. A cursor cannot afford a rebake per frame, so that verdict is reachable on its own: every reason a player can be refused is decided before a single triangle is cut, and a preview call runs exactly that much and stops. Given the rebake context it needs nothing else — it checks the ghost against what that context last carved, under the rules that rebake ran with. There is no building list and no second ruleset to keep in step, so a preview that says yes over a rebake that says no cannot happen. (Rebaking without a context means supplying both of those yourself, and then it can: a list that was never accepted, or rules stricter than the rebake got, each answer confidently and wrongly.) A malformed call still throws — an unquantized centre, a stale shape id, a zero-area rectangle — so what the player did and what your code got wrong never arrive on the same branch.
- **Footprints are rectangles, oriented boxes, and hexagons standing in for circles.** A rectangle needs no setup. Everything else comes from a per-stage shape catalog built once at load: a placement then names a shape in it, one of its turns, and a centre — an oriented box turns in `M` quantized directions around the full circle. Before carving, the rebaker widens every footprint by the bake agent radius, so the spacing that leaves two buildings flush is *not* the size you authored. Ask for it instead: two shapes meet exactly when their centres differ by a tiling delta, and the expansion table either hands you that delta or snaps a free-hand position onto the shape's own lattice. Boxes and hexagons tile the plane; rounder shapes place and carve perfectly well but cannot be packed wall to wall, and the catalog says which is which.
- **Wall-to-wall packing is a game rule, so it is turned on explicitly.** By default two buildings may not even graze each other; with contact allowed, a shared edge, a shared corner and a collinear overlap are accepted and carved as one merged obstacle. Two things stay rejected whichever way the flag is set: overlapping interiors, including one building nested in another (which would hand the player a building with a courtyard in it), and a footprint touching the walkable boundary (which would be accepted while carving nothing at all).
- **Placing a building on a 22,321-triangle stage costs about 4.6 ms and 2 KB.** Every rebake starts from the stage's original mesh and carves the whole current building list out of it — a carved mesh is never carved again, so small errors cannot pile up over a long match — but it reuses what the previous rebake established, patching the part that did not change instead of rebuilding it. That shortcut holds as long as the building list stays in placement order: 96% of rebakes patch, against 18% for the same set sorted by position, and a per-context tally reports which of the two your game is getting. Most of the remaining work scales with the size of the map rather than with how much changed, so applying eleven placements at once costs about what one costs, and each building already standing adds roughly 0.09 ms.
- **Installing the result is free.** The swap rebinds the query, pathfinder and funnel the agent system already holds, and re-extracts the ORCA obstacles into buffers it keeps across swaps, so it allocates nothing — the whole cost of a placement is the rebake. Reseeding the agents afterwards is yours to call, and it is not optional: every agent still holds a triangle index and a corridor pointing into the mesh that was just replaced, and both are hashed frame state. The per-stage snapshot is immutable and shared read-only across rooms, the per-room context holds the work buffers, and both are built at load — the first rebake in a cold process pays a few hundred milliseconds of JIT, which prewarming absorbs at load instead.
- **The NavMesh stays out of the state hash, and a fingerprint stands in for it.** The mesh is large, and rebuilding it is deterministic anyway, so peers compare one small value instead: implement the nav fingerprint source and the engine folds that value into the environment fingerprint exchanged with a full state. A diverged mesh then surfaces at join or resync, rather than several ticks later as an unexplained agent-position desync. A new callback fires once a received full state has been applied, and that is where a joining peer rebakes — from the building components the state just restored. Which is why the building set belongs in frame state, and not in a system-local list no joiner can reproduce.
- **Known limits.** The base mesh must be single-level (stacked floors and bridges are refused when the context is created, with the reason named), each footprint must be convex, and a base mesh carrying non-uniform area or cost values loses them on re-triangulation. A rebake is a discrete event, not something to call every frame. A preview writes its ghost into storage the context owns — and, since 0.8.2, the clip stage's reused buffers live there too — so it belongs on the thread that rebakes, one previewer per context.

### Navigation — a smaller triangle, a faster baker

- **`FPNavMeshTriangle` is 88 bytes, down from 120.** Its six stored portal vertex indices collapse into one bit per edge: a portal pair is always a permutation of that edge's own two vertices, so all those indices really carried was whether the pair is flipped — and the neighbour index already says whether an edge has a portal at all. A 22k-triangle stage now holds about 1.9 MB of triangle data per mesh instead of 2.7 MB, and that saving counts three times over, since the base, installed and retired meshes are all resident across a swap.
- **The build pipeline got substantially faster on large meshes, with byte-identical output.** A conforming input skips re-triangulation entirely, T-junction candidates are narrowed by a uniform grid hash instead of a full scan, and adjacency is ordered by a two-pass radix sort. One of those was a real defect: the edge key's XOR hash collided systematically on large meshes and degraded adjacency building to near-quadratic. Bake input is also snapped to the placement grid and re-welded as the pipeline's first step, which is what lets the runtime rebaker accept a shipped asset at all.
- **`FPNavMesh` carries logical counts alongside its arrays**, so storage can be pooled and recycled across swaps rather than reallocated per rebake; the contents are read through spans bounded by those counts.

### Desync diagnostics — name the build before the component

- **The component registry now reports a layout fingerprint, because the registered type set is itself state-hash input.** The layered hash folds in every registered type — including the ones with zero live instances — so two peers that register *different* type sets can never agree on a hash, however identical their worlds. The case that prompted this: a Unity Editor session registers components from editor-only test assemblies while a dedicated server has none of them, so every tick diverges from the first, and the per-component breakdown points at symptoms rather than the cause. The fingerprint covers the type set and each type's sizing. It is logged at boot on every peer, printed alongside a hash-mismatch diagnosis with the advice to compare it *first*, and folded into the environment fingerprint compared at join — so this mismatch reads as one line, instead of a cross-reading of two logs, an asmdef and the hash implementation.
- **The environment fingerprint now has a slot the game owns.** The engine folds three sources of its own — the registry layout, the static colliders and the NavMesh — and a game can add a fourth for anything that must be identical across builds but is deliberately outside the state hash. The rebake shape catalog is the case that prompted it: a placement is only a *reference* into that table, so two builds that disagree about the table carve different meshes from identical commands, and nothing looks wrong until the first building goes down. Tuning tables, asset id maps and balance data have the same shape. A mismatch reports each local source separately, so a game-data difference does not read as a NavMesh problem; contributing nothing is a no-op.

### Breaking changes

- **The baked NavMesh binary format advanced to version 4, so `.bytes` assets must be re-exported.** The portal indices are gone from the on-disk triangle, and the bake now snaps and re-welds its input onto the placement grid — an asset exported before this is refused by the runtime rebaker as not grid-snapped. Re-bake and re-export each stage's NavMesh from its scene.
- **`FPNavMesh.Vertices` / `Triangles` / `GridCells` / `GridTriangles` are spans over the live range, not arrays.** The backing arrays may be larger than their contents now that they are pooled, so the matching `VertexCount` / `TriangleCount` / `GridTriangleCount` are the truth about length. Code that held one of those arrays needs to read through the property instead — and must not cache it across a swap.
- **`FPNavMeshTriangle` lost its six `portal*` fields.** Read portals through `GetPortal(edgeIndex, out left, out right)`, which returns `(-1, -1)` for a boundary edge.
- **`EcsDebugBridge.RegisterNavMesh(mesh, query)` became `RegisterNavMeshProvider(provider)`** (with a matching unregister). A cached mesh goes stale at the first runtime swap, so the bridge reads through the provider; consumers should read `NavMesh` / `NavQuery` once into a local per callback rather than twice across a swap.

### API additions

- **`FPNavMeshRebaker` is new** — `CreateContext` / `CreateSnapshot` for the per-room and per-stage objects, `TryRebake` / `TryRebakePlacements` for the game-facing form (a refusal is `false` plus a reason), `Rebake` / `RebakePlacements` for the throwing form used by tests and tooling, `ComputeFingerprint` for the cross-peer check, and on the context `Snapshot`, `CommitSwap`, `ShapeExpansion` and `PatchOutcome`. **`TryValidateOne` / `TryValidateOnePlacement`** are the preview that stops before the first triangle is cut: given the context, the ghost is the only argument and `rules` defaults to the ones that context rebaked under; given a snapshot instead, you pass the accepted list, its live count and an `FPBuildingPreviewScratch`.
- **The placement types are new** — `FPBuildingRect`, `FPBuildingPlacement`, `FPBuildingPlacementRules`, `FPBuildingRejection` / `FPBuildingRejectionInfo`, `FPBuildingPreviewScratch` (the buffers a stateless preview reuses, so a per-frame call allocates nothing), and the shape table: `FPBuildingShapeCatalog` with its `Hash` and `MaxVertexCount` (the widest entry, which is the headroom a ghost of any shape needs), `FPBuildingShapeCatalogBuilder` (`AddObb` / `AddHexagon` / `Add`), and `FPBuildingShapeExpansion` (`TryTilingDelta`, `TrySnapToLattice`).
- **`FPGeoPredicates` is new** — the exact `Orient2D` / `InCircle` predicates the triangulation rests on, plus the placement grid: `Quantize`, `IsOnGrid`, `Snap` / `Unsnap`, `SNAP_FRAC_BITS` and `MAX_SNAPPED_COORD`. `FPConstrainedDelaunay` and `FPConvexOffset` (miter expansion of a convex ring) are new alongside it.
- **`FPNavAgentSystem` gained `SwapNavMesh(mesh)`** — install a rebaked mesh, rebinding the query, pathfinder and funnel it holds — **plus a four-argument form** taking instances you built yourself, **`ReseedAgents(...)`**, and **`CurrentMesh` / `CurrentQuery`** for reading the live instances instead of caching them.
- **`INavFingerprintSource` and `IGameFingerprintSource` are new** — implement on a registered system to have the engine fold your value into the environment fingerprint. **`ComponentStorageRegistry.LayoutFingerprint` / `LayoutTypeCount`** expose the registry's own.
- **`ISimulationCallbacks.OnFullStateApplied(engine, frame)` is new** — a default no-op, so existing implementations are unaffected. It runs after a received full state is live, including one whose hash did not match, and must not throw.
- **`FPNavAvoidance.LoadObstacles` gained a count-taking overload**, so a swap can re-extract obstacles into buffers it already owns.
- **`RejectionReason` gained `InvalidPlacement` (11)**, appended.

### Samples

- **Brawler places and removes buildings during a match.** A player command carries a shape and an orientation into the deterministic command stream; the tick rebakes, swaps, reseeds, and reports a refusal back to the player who caused it. Its catalog holds a deliberately non-square 2×1 oriented box in 16 turns and a hexagon that tiles, hexagon placements snap onto the hexagon's own lattice so consecutive ones land flush, and every peer builds its rebake context through one factory — the client and the dedicated server once disagreed about whether there was a catalog at all, and spent the match trading resync verdicts. A headless bot demo drives placements on an interval for soak runs, and a client that joins mid-match rebakes from the building components its full state restored.
- **The Brawler stages and the Field test asset are re-exported to the version-4 format**, grid-snapped so they can be rebaked at runtime.
- **The Unity NavMesh visualizer follows a runtime swap.** Connected to a running session it re-reads the live mesh when a placement replaces it — rebinding the query and clearing path results, which were indexed into the old mesh — without resetting an in-progress editor experiment, and without overwriting a file the user loaded mid-play. **The Godot addon is redeployed** with the rebaker.

> Guide: [Runtime NavMesh Rebake](Docs/Navigation.Rebake.md) — placing shapes, what gets rejected, lifecycle, determinism and the measured costs.

## [0.7.1] - 2026-08-04

### Tests — the engine-agnostic suite runs headless under `dotnet test`

- **~1,600 engine-agnostic tests moved off the Unity Test Runner into a single dotnet project, `Klotho.Runtime.Tests` (NUnit).** The deterministic core — fixed-point math, ECS, physics, navigation, networking, replay, and the desync/probe diagnostics — now runs headless under `dotnet test` in a couple of seconds instead of a batch-mode editor boot. Brawler's EditMode suite drops from 2,552 tests to 918; what stays behind is what genuinely needs the editor — the Unity `Vector`/`Quaternion`/`AnimationCurve` parity oracles, the GC-allocation constraints, the Gameplay-assembly systems, and full engine integration. NUnit 3's classic assertions match the API the editor tests were already written against, so the bulk of the move is source-identical; the pure test harness (headless simulation, transport, sweep matrix) is shared into the new project rather than converted.
- **The two dotnet test projects collapsed into one.** The former `Klotho.Core.Tests` (xUnit) — home of the headless contract, entitlement, replay-fidelity, and NavMesh-obstacle tests — was converted to NUnit and folded into `Klotho.Runtime.Tests`, ending a split that existed only by test framework and not by scope, since both exercised the same runtime assembly. New engine-agnostic tests now have one home and one convention.

## [0.7.0] - 2026-07-23

### Navigation — agents avoid walls, not just each other

- **ORCA avoidance now steers agents around static geometry — walls, cliffs, and obstacle blocks — on top of the existing agent-agent avoidance.** Each nearby obstacle edge contributes a velocity half-plane (the RVO2 obstacle line, ported to FP64), so an agent's chosen velocity is one that clears both the crowd and the environment in the same solve. Unlike the reciprocal agent lines — which the solver relaxes when a crowd is over-constrained — obstacle lines are **hard constraints** the linear program never relaxes, so a velocity can never leak through a wall no matter how packed the surrounding agents are. Convex and non-convex (reflex) obstacle rings are both handled. It is opt-in and layers onto the same avoidance object, so a game that only wants agent-agent avoidance is unchanged.
- **Obstacles come from two interchangeable sources in one flat format.** The NavMesh's own boundary is the first: a new extractor walks the open boundary edges — orienting each edge by the mesh interior rather than assuming a triangle winding, and chaining them around shared vertices through the walkable fan so pinch and bowtie vertices resolve correctly — and emits obstacle rings with outer boundaries and holes wound consistently, automatically. The second is caller-supplied convex polygon rings, for procedurally placed blocks that never went through a bake. Both feed the same load call, and a single helper on the agent system extracts-and-loads the current NavMesh's boundary in one step.
- **Obstacle selection follows the NavMesh graph, so a stacked floor's walls don't bleed through.** The agent system picks obstacle candidates by walking the NavMesh adjacency outward from the agent's own triangle, considering only walls reachable on its own floor or ramp — an upper storey whose walls overlap in the XZ plane never constrains the agent below it. Expansion is bounded by a per-edge step-delta floor test, a padded range, and a climb cap that auto-derives from the mesh's recorded bake slope where present; an agent that can't be localized falls back to a full scan. Only the *selection* is graph-aware — the half-plane math stays 2D and the hot path stays allocation-free.

### Navigation — clearance that matches the funnel path

- **A baked NavMesh now records the agent settings it was baked with, and the runtime uses the radius to cancel double-counted clearance.** A boundary is already inset from the real wall by the bake agent radius, and ORCA independently holds an agent its own radius off the obstacle line — so a naive setup stops agents roughly two radii short of a wall and chokes tight corridors. The asset carries its bake radius (alongside slope, height, and climb) in a self-describing settings block, and loading the boundary auto-applies it as an inset that cancels the baked offset: under a matching bake-and-simulation radius the boundary itself becomes the constraint and agents hug corners exactly as the point-agent funnel path does. The inset is per-peer local config that rides the asset automatically, and a consumer may still override it after loading.
- **The obstacle time horizon is short, so an agent moving along a wall slides past it rather than braking against it.** The horizon decides how far ahead a wall becomes a hard constraint; keeping it short means an edge an agent is merely travelling parallel to doesn't turn into an active constraint, so agents follow walls cleanly instead of decelerating and hugging them.

### Breaking changes

- **The baked NavMesh binary format advanced to version 3, so `.bytes` assets baked by earlier versions must be re-exported.** The format gained the bake-settings block (agent radius / slope / height / climb) the clearance inset reads at load time; an older file has no such block and will not load. Re-bake and re-export each stage's NavMesh from its scene.

### API additions

- **`FPNavMeshObstacleExtractor` is new** — extracts ORCA obstacle rings (`FPVector2[]` vertices + `int[]` polygon offsets) from a NavMesh's boundary; build/load-time only.
- **`FPObstacleVertex` is new** — the static-obstacle vertex struct (flat-array ring: point, unit direction, convex flag, prev/next, polygon index), the FP64 equivalent of the RVO2 obstacle vertex.
- **`FPNavAvoidance` gained `LoadObstacles(FPVector2[] vertices, int[] polygonOffsets)`, `ObstacleRadiusInset`, and a `TimeHorizonObst` defaulting to a short horizon**, plus obstacle diagnostics (loaded count, selected count, obstacle-line overflow, and which selection path ran).
- **`FPNavAgentSystem` gained `LoadNavMeshObstacles()`** — extracts and loads its own NavMesh's boundary in one call (invoke after configuring avoidance) — **and `MaxClimbWithinHorizon`** for the graph-local selection's climb cap when the mesh records no bake slope.
- **`FPNavMesh`'s constructor gained optional bake-settings parameters** (`bakeAgentRadius` / `bakeMaxSlopeDeg` / `bakeAgentHeight` / `bakeAgentClimb`, all defaulting to zero) and the matching read-only properties; existing callers that omit them are unchanged.

> Obstacle avoidance is per-peer local — obstacle geometry is not on the wire, in a frame, or in the state hash. Every peer loads the same baked geometry and computes identical avoidance velocities, so in a server-driven session **both the client and the server must load the obstacles**; wiring only one side makes the velocity solve diverge. See [Navigation §Static Obstacles](Docs/Navigation.md#static-obstacles-orca).

### Samples

- **Brawler wires NavMesh obstacle avoidance on both its client and its dedicated server**, so bots steer around the stage walls; its stages are baked with a small agent radius so the clearance lines up end to end.
- **The NavMesh visualizer draws the extracted obstacle rings** on both the Unity editor window and the Godot dock, so a stage's obstacle boundary can be inspected before it ever runs; the Godot samples ship the same view.

## [0.6.1] - 2026-07-21

### Profiling the simulation tick

- **A per-system profiler now shows where each tick's CPU and allocation actually go.** Per registered system it accumulates the execution count, the average and worst-case (peak) execution time, and the total and worst-case per-tick heap allocation — so the systems that dominate the frame budget, or leak garbage every tick, are named from a measurement rather than a guess. The peak column surfaces the occasional multi-millisecond hitch that an average hides, and the allocation column is a standing check on the "no per-tick garbage" rule: a system that should be allocation-free but isn't shows up immediately. It counts every execution, including re-simulated rollback ticks, because those are real cost. The profiler is a development aid: off by default, allocation-free on the steady path when off (the timing and allocation probes are not even called), and per-peer local — the flag is not wire-propagated, so measure on the authoritative peer or a replay. Like the component-memory report, it prints once at match end, on the same log channel.
- **Warmup executions are kept out of the steady figures.** A system's first ticks pay one-time costs — JIT, lazy initialization, buffer growth — that would otherwise make a genuinely clean system look like it allocates forever. Each system's early executions fold into a separate warmup bucket, so the reported average, peak, and steady allocation reflect real gameplay while the warmup figure stays visible rather than discarded. A genuine mid- or late-match one-off (a match-end event, say) correctly stays in the steady column, since only the opening ticks are set aside.

### Runtime allocation

- **The physics broadphase no longer allocates on every tick.** It ordered its collision-pair lists with the standard library's `List.Sort(IComparer)` — which boxed the value-type comparator at the call site and, inside the sort, had the runtime build a throwaway `Comparison` delegate from the comparer on every call — so each of the three sort sites (the spatial-grid pairs, the dynamic-vs-static pairs, and the trigger pairs) leaked garbage every tick a match had moving bodies. The sorts now use an allocation-free in-place routine that keeps O(n log n) and produces the identical ordering, so the change touches only the garbage, never the simulation result — it is byte-identical and determinism-neutral. Measured on the Brawler sample, the physics system's per-tick allocation dropped from ~160 bytes to zero.

### Breaking changes

- **`ISimulationConfig` gained `SystemPerfMonitoring` (get-only).** A custom implementation must add it; the built-in `SimulationConfig` and the Unity and Godot config assets already carry it, so only hand-rolled implementers are affected. It is opt-in (default off) and per-peer local — not part of the config wire.

### Samples

- **Brawler's stage floors no longer drop a shielding player through the map.** Two floor tiles were missing the static-collider tag the exporter keys on, so they were silently left out of the exported physics data — a character that walked onto them with its trap knockback suppressed (while shielding) found no ground beneath it and fell to its death. The tiles are tagged and re-exported.

## [0.6.0] - 2026-07-17

### Component storage — sizing the ECS heap

- **A component type can now cap how many instances it reserves, instead of every type sizing for the full entity budget.** Storage is laid out once and held for every frame the rollback ring retains, so a type that only ever holds a handful of instances but reserves for the whole entity count wastes that space on every retained frame. A `maxCount` caps a type's concurrent-instance slots, and the saving multiplies across the ring. It is authored two ways, combinable: a build-time default on the component (`[KlothoComponent(id, MaxCount = N)]`) as a conservative safe bound, and a per-type config override (`ISimulationConfig.ComponentMaxCountOverrides`) for game- or level-specific tuning that wins over the attribute. A type with neither reserves the full budget exactly as before. The cap only shrinks the reserved layout — it never enters the serialized state or the state hash — so a capped match is byte-identical to an uncapped one; and because the cap travels on the config wire, a server-pushed client and every peer size their heap identically. Exceeding a type's cap fails fast at the offending add (uniformly on every peer) rather than corrupting the heap, so a cap set too low surfaces immediately; singletons stay a single slot regardless.
- **A game can now drop component types it never uses out of the reserved layout entirely.** A type no registered system ever touches still reserves its full per-frame footprint; listing it on a reservation denylist removes its storage layout completely — reclaiming the whole reservation, including the entity-indexed floor that a `maxCount` cap alone cannot shrink. The denylist names only the types to drop, so forgetting one merely reserves it (never a crash), and types are declared through the component registry rather than as raw ids. Engine-required types (transform, random seed, match-end state, and the like) are force-excluded, so a denylist can never accidentally strip a type the engine depends on. Reach for this sparingly: a type sitting at zero instances is not automatically removable, because a system that filters or checks for it opens its storage even at zero — and accessing a dropped type raises a clear error at a single chokepoint. Like the cap, the denylist is process-global and carried on the config wire, so server-pushed clients drop the identical set; an empty denylist is byte-identical to before.

### Measuring before tuning

- **A component-memory report shows where the ECS heap actually goes.** Per registered type it breaks down the reserved, live, and wasted bytes — per frame and multiplied across the rollback ring — with the totals that tell you which few types dominate, so caps are chosen from a measurement rather than a guess. An opt-in peak sampler accumulates each type's high-water live count over verified ticks — immune to prediction and rollback double-counting — and recommends a cap from the observed peak. The sampler is a development aid: off by default, allocation-free on the steady path when off, and per-peer local (it is not wire-propagated, so measure on the authoritative peer or a replay).

### Breaking changes

- **`ISimulationConfig` gained `ComponentMaxCountOverrides`, `PrunedComponentTypeIds`, and `ComponentMemoryPeakSampling` (all get-only) plus `SetRuntimePrunedComponentTypeIds(int[])`.** A custom implementation must add them; the built-in `SimulationConfig` and the Unity and Godot config assets already carry them, so only hand-rolled implementers are affected.

### API additions

- **`KlothoComponentAttribute` gained an optional `MaxCount`, and a new `[KlothoCoreComponent]` marks the engine-required types a denylist can never drop.** Existing components are unaffected — no `MaxCount` means the full entity budget as before.
- **`EcsSimulation`'s constructor gained optional `maxCountOverrides` and `prunedComponentTypeIds` parameters** (both default to none, i.e. unchanged), and **`Frame` gained `GetLiveCount(int typeId)`** — a read-only live count by type id used by the memory diagnostics.
- **The config wire (`SimulationConfigMessage`) now carries the per-type caps and the reservation denylist**, so a server pushes them to its clients; the fields are appended, but the reference lobby, dedicated server, and clients should run matching versions so every peer sizes its heap identically.

### Samples

- **Brawler caps its components and prunes one it never uses.** Its gameplay components carry conservative `MaxCount` bounds, its config trims the engine's core components to the game's actual counts, and it drops the single registered component no Brawler system touches — a worked before/after of both levers. The dedicated server gained a `--memreport` mode that dumps the full registered set and its per-frame reservation without running a match, for sizing the caps.

> Guide: [ECS Memory Optimization](Docs/ECSMemoryOptimization.md) — measuring the heap, choosing caps, and when (not) to prune.

## [0.5.7] - 2026-07-14

### Desync diagnostics

- **When peers disagree, the engine now pinpoints where they diverged instead of only reporting that they did.** State hashing is layered: each tick's hash breaks down into the whole-frame hash, a hash and count per component type, and a hash per snapshot-participant system — so a divergence can be attributed to the exact component type or system that differs, not just a mismatched total. The breakdown is a byproduct of the hash the engine already computes, so the steady per-tick path stays allocation-free.
- **A short rolling window of recent per-tick hashes is retained during play**, so a divergence can be read against the ticks around it rather than only at the tick it surfaced. It is on by default and can be tuned down or disabled.
- **On detection, an online probe exchanges hashes between the disagreeing peers to localize the divergence.** A peer asks the other for its per-tick hashes across the disputed window, narrows to the first tick they disagree on, then requests that tick's component/system breakdown — concluding with a verdict that names the tick and the diverging layer. Peer-to-peer, it also classifies whether the peers executed **different inputs** (a propagation problem) or the **same inputs produced a different result** (a determinism problem), by digesting the confirmed command set alongside the state. A server-driven client settles the same question directly against the server's verified state. The probe path is budgeted and rate-limited; a forged or flooding probe can at most produce a misleading log line. See the [Desync Diagnostics](Docs/DesyncDiagnostics.md) guide for reading the resulting logs and verdict.

### Replay fidelity

- **A predicted tick that is later verified is now recorded to the replay.** Recording happens at the moment a tick is confirmed, so a tick that first ran as a prediction — and matched on arrival — no longer leaves a hole in the replay, and a late real command that corrects a predicted tick overwrites the recorded entry instead of leaving a stale one.
- **A corrective reset or resync now ends the replay cleanly at the last verified tick before the jump.** A full-state reset moves the simulation onto a new lineage with no recorded transition, so recording past it made playback diverge; the recording now stops at the pre-reset boundary. This holds on every path a reset originates — the host that initiates it, a peer that receives it, and a server-driven client that resyncs — and a completed replay no longer trails one never-recorded tick past its end.

### Fixes

- **The diagnostic response path no longer trusts wire-supplied lengths or tick ranges.** A crafted response could satisfy a payload's length check through 32-bit overflow and drive a multi-gigabyte allocation, and a crafted request's tick window could spin the responder in an unbounded loop — stalling the responding peer, and on a dedicated server the whole room. Both are now bounded.
- **A peer-to-peer divergence verdict pairs the local and remote hashes from the same tick.** The remote hash had been taken from the detection tick while the local hash came from the (often earlier) first diverging tick, so the logged pair could be internally inconsistent; the verdict now carries the diverging tick's remote total.
- **A departed peer's probe bookkeeping is cleared on disconnect**, so a recycled peer id cannot inherit a stale entry and suppress a later diagnosis.
- **A dedicated server rate-limits full-state requests**, so a single client cannot force repeated full-state rebuilds.

### API changes

- **`SendSyncHash` now also carries the command-set hash** — `SendSyncHash(int tick, long hash, long cmdHash)`. Custom `IKlothoNetworkService` / `IServerDrivenNetworkService` implementers must add the parameter. The extra hash drives the input-vs-state divergence classification and does not affect recovery.

## [0.5.6] - 2026-07-12

### Match results reported to the lobby

- **A dedicated server now reports each match's verified outcome back to the lobby**, so the game backend (persistence, leaderboards, rewards) hears the result from the server authority — never from a client. The game authors the payload: its match-end event implements the new `IMatchResultProvider`, exposing an opaque result blob (winner, per-player stats, acquisitions) assembled from verified simulation state at the moment the match ends. The engine and the wire carry only the bytes — the game owns the schema on both ends. Opt-in: an event that does not implement the interface reports nothing, and with no lobby wired nothing is emitted.
- **Verified identities travel alongside the result, outside the game payload.** The report carries a per-player roster of the lobby-verified account and display name — including players who left before the end — keyed by the same player id the game blob uses, so the backend joins stats to accounts by id. The deterministic game payload itself stays identity-free.
- **Delivery is at-least-once and intake is idempotent.** The server appends each result to a local crash-backstop journal, then sends and re-sends until the lobby acknowledges; a reconnect re-flushes everything un-acked. The lobby hands the result to the game backend through a new `IMatchResultSink` seam and acknowledges only after that handoff returns cleanly — a backend failure withholds the ack so the server retries, and a duplicate is acknowledged without being processed twice. Results are flushed ahead of the room's state report, so the lobby processes the outcome before the room's reclaim signal.
- **Aborted and abandoned matches are reported too.** A server-authoritative mid-match abort (state divergence) and the abandoned case — every player left mid-match with no end ever reached — arrive as an abort notification with a reason code. The two reuse the same "no culprit id" value with different meanings (unknown culprit vs. the whole roster walked away), so penalty and match-void policy should branch on the reason, never on the id alone. A match that never started is not reported; the lobby's reservation timeout reclaims it.

### Per-match instance identity

- **The lobby now mints a unique id for every match instance when it binds a room.** The match id players share to meet in a room is a rendezvous key — it repeats when the same party re-queues — so keying results by it would discard a real second match as a duplicate. The instance id (`{matchId}#{token}`) is pushed to the server with the room reservation and keys the result end to end; a backend recovers the rendezvous key by taking everything before the last `#`. A server re-pushing its reservations after a reconnect keeps the same instance id, so its own live match is never mistaken for a conflicting one.

### Fixes

- **A live room's reservation could be silently dropped by the dedicated server's release gate.** Two defects sat on the same gate: the server released a room's reservation only on the empty state while the lobby also reclaims on disposing — leaving a window where a reservation pushed for the next match was wiped — and a transient failed room read was reported as if the room were empty, releasing a live room's entry (and with it, the key its result would need). The gate now releases exactly once on a live-to-terminal transition, and a failed read holds the last known state instead of masquerading as empty.
- **The demo stage selector no longer trusts its input's trailing character blindly.** The dev lobby derives a stage — which also drives the bot count — from the match id's trailing digit; the parse now accepts ASCII digits only (a fullwidth digit would have produced an unbounded bot count) and clamps to the stages the demo actually ships.

### API additions

- **`IMatchResultProvider` is new** — an optional companion to `IMatchEndEvent` exposing the game-authored result blob (`MatchResultData`, a `byte[]`; null = no result) that the server authority reads at match end. Existing match-end events are unaffected.
- **`RoomManagerConfig.OnRoomCreated` / `OnRoomDraining` are new** — per-room lifecycle hooks a host can subscribe: one fires after a room is fully constructed and before it goes active (the seam for attaching per-room engine and network-service subscriptions), the other fires exactly once on the room's own update thread when it starts draining. Both are optional and default to no-op.

### Samples

- **Brawler carries a worked result payload end to end.** Match end assembles a per-player result — placement (deterministically ranked), remaining stocks, accumulated knockback, and acquired skills/consumables, keyed by player id — onto its game-over event, and both the single-room and multi-room dedicated servers report it to the dev lobby along with abort and abandoned-match notifications.
- **The reference lobby wire grew the result messages and the reservation push now carries the match instance id**, so the sample lobby and dedicated server must run the same version.

> Guides: [Lobby integration §4-F](Docs/LobbyIntegrationGuide.md#4-f-match-result-reporting-sd-multi-room) (the report channel end to end) · [Game-developer API §3.7](Docs/GameDevAPI.md#37-match-result--imatchresultprovider) (authoring and reading the result blob).

## [0.5.5] - 2026-07-11

### Navigation — ORCA avoidance fixes

- **Fixed the ORCA half-plane missing the agent's own velocity offset.** `ComputeAgentOrcaLine` anchored each half-plane at `u * 0.5` instead of `agentVelocity + u * 0.5`, so every constraint was shifted toward the origin and the linear program could accept velocities that don't actually satisfy reciprocal avoidance with the neighbor. Coincident agents (near-zero relative position) now get a small, deterministic separation nudge instead of an undefined direction.
- **`MAX_NEIGHBORS` is now enforced when building ORCA lines.** The constant existed but nothing bounded the neighbor loop, so on a crowded scene the ORCA lines came from whichever in-range neighbors were iterated first rather than the closest ones. A bounded closest-N selection now feeds the ORCA line pass.
- **The velocity solver now recovers from an infeasible constraint set instead of giving up.** When the ORCA half-planes can't all be satisfied at once — a deeply overlapping or heavily crowded cluster — the 2D linear program had no fallback and could leave an agent without a proper separating velocity. A three-dimensional program now takes over that case, relaxing to the velocity that minimizes the largest constraint violation, so a crowded agent keeps a sane avoidance velocity and overlapping agents still push apart.

> The half-plane velocity-offset fix and `MAX_NEIGHBORS` enforcement were contributed by xhocquet.

### Navigation — settling a crowd at its destination

- **Agents that stop on top of each other now spread into a non-overlapping cluster.** Velocity-space avoidance only steers agents that are still moving, so a group converging on the same destination — or otherwise stopped in a pile — could stay overlapped indefinitely. A position-space correction pass now runs after avoidance each step, nudging any remaining overlaps apart over a few deterministic iterations, including agents that have already arrived and stopped. It adjusts position only, never velocity or desired velocity, and runs only when avoidance is configured, so a game that doesn't use avoidance is bit-identical to before.

## [0.5.4] - 2026-07-08

### Multiple stages per dedicated server

- **One dedicated server can now run its rooms on different stages.** Each match's stage is chosen by the authority — the dedicated server, or the lobby when one is wired, or the host in peer-to-peer — and travels to every peer on the same config channel that already carries the random seed and session settings, so a joiner builds the exact stage the authority picked without any client-side lookup. A game selects its stage assets (geometry, navmesh, layout) from the received `StageId`. `StageId` 0 is the default single stage, so a single-stage game is unaffected.
- **Per-room match config is resolved through a new `IMatchConfigSource` seam.** At room-creation time the server's source returns that room's stage plus an opaque per-match payload, or declines the room — in which case creation is refused and the client is turned away with room-not-found rather than a room being created blind. A lobbyless `StaticMatchConfigSource` maps room ids to stages from a fixed table; a lobby-backed source is filled from reservations (below). With no source wired, every room is created open exactly as before.
- **A match can carry opaque, game-defined dynamic config.** Alongside the stage selector, `MatchConfigData` (a raw `byte[]`) lets the authority set per-match knobs — game mode, rules, difficulty, bot count — which the game decodes and applies deterministically while seeding the world. The engine carries only the bytes; their shape and meaning belong to the game. Empty by default, so it stays a no-op until a game uses it.

### Lobby room reservation

- **The reference dedicated-server lobby now reserves a room's match config before the player connects.** When the lobby assigns a room it pushes that room's stage and match config to the server and waits for the server to confirm before handing the player a ticket, so a player only ever receives an endpoint for a room the server has already set up. A room the lobby never reserved is refused, which stops an unauthenticated peer from claiming a room ahead of the players the lobby placed there. Only the assigned server can confirm its own reservation; a reconnecting server has its active reservations re-pushed; and a ticket is minted only once the reservation commits, so a reservation that rolls back never leaves a usable ticket behind.

### Replays

- **A replay now records the match's stage and dynamic config**, so a recorded multi-stage match plays back on the stage it was actually played on. Replay files written by earlier versions may not load and should be re-recorded.

### API additions

- **`IMatchConfigSource`, `MatchConfigContext`, and `StaticMatchConfigSource` are new** for resolving a room's stage and match config at creation time.
- **`RoomManagerConfigBuilder` gained a match-aware callbacks constructor, `WithMatchConfigSource`, and per-match `WithSimulationConfig` / `WithSessionConfig` / `WithCallbacks` overloads**, so a server can build each room from its resolved match config. The existing plain constructor and the value/factory overloads are unchanged.

### Breaking changes

- **`ISimulationConfig` gained `StageId` and `MatchConfigData` (both get-only).** A custom implementation must add them; the built-in `SimulationConfig` and the Unity and Godot config assets already carry them, so only hand-rolled implementers are affected.

### Samples

- **Brawler demonstrates multiple stages across both dedicated-server and peer-to-peer.** Each stage's baked colliders and navmesh drive the deterministic simulation while an additive scene supplies its visuals; the dedicated server assigns a stage per room, the host chooses one in peer-to-peer, and the client builds whichever stage it receives. Static-geometry fingerprints confirm the stages differ and every peer in a match agrees. Brawler also carries a per-match bot count over the dynamic-config channel as a worked example.
- **The Godot dedicated-server and peer-to-peer samples parameterize their stage as well**, with runtime fingerprint and hash checks confirming per-stage divergence and cross-peer agreement.
- **The dev lobby derives a demo stage and bot count per match** from the requested match id, exercising both the stage selector and the dynamic-config channel end to end.

## [0.5.3] - 2026-07-05

### Sample identity — dependency-free Ed25519

- **The reference identity backend now signs and verifies logins with a dependency-free, pure-C# Ed25519 instead of BouncyCastle.** The samples use Atropos — a Zero-GC RFC 8032 implementation — so the shared identity reference no longer bundles a ~4.6 MB crypto library: the .NET and Godot samples pull it from NuGet (`xpTURN.Atropos`) and the Unity samples reference it as a UPM git package. Nothing changes on the wire — Atropos is byte-identical to any conformant implementation, so tickets minted before the switch still verify and players see no difference.
- **Verifying a login ticket now allocates nothing.** The check a dedicated server runs on every join is Zero-GC after a one-time per-thread warm-up, where it previously allocated several kilobytes per verification; signing a ticket allocates only the returned signature. BouncyCastle remains only as an independent cross-check inside the identity tests, off every runtime path.

## [0.5.2] - 2026-07-05

### Logging — configurable timestamp format

- **The log timestamp format is now yours to set instead of being fixed.** A single `SetTimestampFormat` on the builder applies one format to every sink added afterwards (console and rolling file alike), and each sink can still override it — `AddConsole(format)` or the rolling-file options' `TimestampFormat`. The Unity (`KlothoLogger.CreateDefault`) and Godot (`GodotKlothoLogger.CreateDefault`) entry points each gained a matching `timestampFormat` parameter. Optional: the default is unchanged (`yyyy-MM-dd HH:mm:ss.fff`), so nothing changes unless a format is supplied.
- **A malformed format can no longer make logging throw.** A custom format is validated once when the sink is built and quietly falls back to the default if it is invalid, so a bad config degrades the timestamp rather than tearing down every write. The rolling-file sink also spills to a heap string for a format longer than its stack buffer, so an unusually long timestamp is never silently truncated.

### Navigation — deterministic corridor fix

- **Fixed a long path being truncated from the wrong end.** When a computed corridor exceeded the fixed capacity (`MAX_CORRIDOR`), `FPNavMeshPathfinder` kept the segment nearest the destination and dropped the part nearest the agent — so the corridor never contained the agent's current triangle, and corridor-advance tracking in `FPNavAgentSystem` lost the agent on any sufficiently long path. Truncation is now anchored at the start, keeping the triangles the agent actually walks through first. A length bound on the reconstruction guards against a malformed (cyclic) predecessor chain.

### Samples

- **A baked NavMesh sample was added to Brawler** — the `Field` scene plus its exported deterministic NavMesh data, so the navigation path can be exercised end to end.
- **The samples now log with a compact `HH:mm:ss.fff` timestamp** — the Brawler client and dedicated server, the Godot peer-to-peer and dedicated-server samples, and the Godot dedicated-server host all drop the date (it already lives in the log filename) while keeping the wall clock, using the new format hook.

## [0.5.1] - 2026-07-03

### Trusted player data (entitlements)

- **A player can now carry server-authoritative "entitlement" data into a match.** This is an opaque, lobby-signed blob attached when the login is verified — distinct from the client-authored player config, which a client can freely set. The engine carries it through the join and hands it to the game, which reads it to seed the simulation deterministically. Optional: with no entitlement path wired, nothing changes.
- **Start-of-match loadouts are now checked against what a player actually owns.** A game can supply a guard that cross-checks a client's selection against its entitlement and either passes it, clamps it to an owned default, or rejects it. On a dedicated server the decision is authoritative and broadcast once; in peer-to-peer every peer applies the same deterministic clamp — so an unowned pick can neither desync the match nor grant an unearned advantage.
- **In-match actions can be gated the same way.** A game can supply a gate that drops a client-submitted reliable command whose effect the player isn't entitled to — the action simply doesn't happen. This is aimed at ownership that lives off the wire (e.g. a server-only catalog) rather than in the replicated simulation.

> Guides: [Entitlement lifecycle](Docs/EntitlementLifecycle.md) (how the data flows origin → dispose) · [Lobby integration §9](Docs/LobbyIntegrationGuide.md) (which hooks to wire, plus an end-to-end play test).

### Stronger peer-to-peer trust

- **Each peer-to-peer guest can now re-verify a peer's login itself instead of trusting the host's word.** The host propagates the original lobby-signed ticket and every guest independently checks its signature, so no single peer is the sole authority on who everyone is. When not enabled, the previous host-relayed identity is used unchanged.

### Late join carries entitlements

- **A player joining mid-match now gets the same trusted-data treatment as players present from the start.** A new per-join world-seeding hook lets the game initialize that player's simulation state (e.g. an entitlement-derived loadout) deterministically at the exact tick they enter, on every peer, the same way tick-0 players are seeded. Loadout and action enforcement apply to late joiners too.

### Networking

- **Join ordering hardened for late join** — a join is now sequenced ahead of the same-tick gameplay commands, so the joining player's slot and world setup exist before anything else on that tick runs.
- **A reject reason coming back from a game's identity validator is now clamped to the identity range** — an out-of-range code could otherwise be read as a retryable "room full" and send the client into a retry-loop with a credential the authority had already rejected.
- **Fixed a peer-to-peer late-join desync when joining an in-progress match.** The joiner was not sent the confirmed inputs for the exact tick its state snapshot was taken at, so it re-simulated that tick with empty input while everyone else used the real input — its physics (positions/velocities) diverged within a single step, tripping the first post-join sync check and stalling the joiner out of the match. Most visible when joining during active movement/combat. The join now backfills inputs starting at the snapshot tick, matching the reconnect and desync-resync paths.

### API additions

- **Identity validation can return an entitlement blob alongside the verified account** via a new `Accept` overload; the existing one is unchanged.
- **The engine exposes each player's entitlement (`GetPlayerEntitlement`)** for use while seeding the world.
- **Peer-to-peer setup gained an opt-in to wire the loadout guard and enable ticket propagation.**

### Breaking changes

- **`ISimulationCallbacks` gained `OnPlayerJoinedWorld`.** Every implementer must add it; leave it empty when there is no per-join state to seed.
- **`IServerDrivenNetworkService` gained `GetPlayerEntitlement`.** Custom implementers must add it.
- **`IKlothoEngine` gained `GetPlayerEntitlement`.** Consumers only *calling* the engine are unaffected; a custom or mock engine implementation must add it.
- **Custom transports must deliver reliable-ordered messages on a single per-peer stream across both send and broadcast.** Late join relies on a roster update reaching a peer before the join that consumes it. The built-in transport already satisfies this; a custom `INetworkTransport` that routes broadcasts through a separate channel must be corrected.
- **A verified account longer than 62 UTF-8 bytes is now rejected at join instead of being silently truncated.** The account is an identity key, and truncation could collide two distinct accounts into one roster identity. A custom `IPlayerIdentityValidator` must ensure the account it accepts is at most 62 UTF-8 bytes; otherwise those users — previously admitted with a truncated account — are now turned away with the identity-invalid reason. Display names are unaffected (still truncated, as they are cosmetic). The reference validator already bounds account length, so it is unaffected.

### Samples

- **The Brawler sample now wires lobby entitlements** (config-driven on/off, mode-aware), demonstrating loadout seeding and in-match action gating end to end. The dedicated-server demo's guest permissions were aligned with the peer-to-peer rules.
- **Fixed the dedicated-server sample handing remote clients a loopback address** — the lobby now advertises the server's real address instead of the local one.

## [0.5.0] - 2026-06-28

### Verified player identity from the lobby

- **Players can now bring a verified identity into a match.** When a lobby issues a login ticket, the engine carries it through the join handshake and asks the game to verify it — an online check on dedicated servers, or an offline signature check in peer-to-peer — then shares the confirmed account and display name with everyone in the room. This is optional: with no lobby configured, sessions behave exactly as before.
- **A join with a bad login is turned away cleanly.** An expired, invalid, already-used, or banned login is rejected with a specific reason and without taking up a player slot, so the game can ask the user to sign in again instead of silently retrying.
- **Reconnecting players keep their identity.** A returning player's account and name are restored from the session rather than re-checked, because a one-time login ticket cannot be presented twice.
- **For LAN or lobby-less play, a client may suggest its own display name.** This unverified nickname is used only when no verifier is configured; whenever a lobby verifier is present it is ignored, so it cannot be used to impersonate someone.

### Consistent names and live presence

- **Every player now sees the same display name for each participant.** The host (peer-to-peer) or server (dedicated) is the single source of names and shares them through the room roster, so a player is no longer shown a different — or blank — name depending on who is looking.
- **Spectators and clients now see connection changes as they happen** — a player dropping, disconnecting, or reconnecting is reflected live rather than only at the next full sync.
- **A player's own ready state now updates immediately** on their own screen instead of waiting for a round-trip.

### Dedicated-server slot hygiene

- **A peer that connects but never joins no longer holds a slot forever.** On a dedicated server a peer could finish the transport connection (and, in a multi-room server, be routed to a room) yet never send its first message — to join, reconnect, or spectate — and the server would keep its slot reserved indefinitely, slowly starving the room of capacity. Such a peer is now disconnected after a short grace period (10s) if it stays silent, freeing the slot; a peer that joins, reconnects, or spectates within that window is unaffected.

### Serialization

- **`FixedString32`/`FixedString64` are now serialized directly.** These fixed-size text fields can be used in game-defined messages and configs without writing serialization code by hand.
- **`List<T>` and `T[]` of `[KlothoSerializableStruct]` elements are now serialized directly.** Lists and arrays of serializable structs are handled automatically wherever they appear, with no hand-written serialization code.

### Breaking changes

- **The player name field was renamed and an account field was added.** `IPlayerInfo.PlayerName` is now `IPlayerInfo.DisplayName`, and a new `IPlayerInfo.Account` (a stable login id, empty when no lobby is used) was added. Game code that read `PlayerName` must switch to `DisplayName`.
- **The join and roster network format changed, so clients and servers must run the same version.** How the player roster travels over the wire was unified into one compact per-player record; there is no compatibility with older builds on the wire.
- **A dedicated-server identity validator now receives the routed room.** `IdentityValidationRequest` gained a `RoomId` field and a matching constructor argument, so a server-driven validator can bind a ticket to the specific room the player was routed to (the lobby rejects a player who routes to a room their ticket is not bound to). Game code that *implements* a validator only reads the new field — no change required; only code that *constructs* `IdentityValidationRequest` (typically a custom validator's own unit tests) must pass the new argument.

### Dependencies — bundled `Unsafe.dll` and LZ4 removed

- **The package no longer ships `System.Runtime.CompilerServices.Unsafe.dll`** — Unity projects that also obtain this assembly from elsewhere (notably the Unity AI Assistant package, or Burst in IL2CPP player builds) could hit a compile error (`CS0103: 'Unsafe' does not exist…`) or an IL2CPP link failure caused by two copies of the same assembly identity. The handful of low-level helpers the core actually used (`SizeOf`/`As`/`AsRef`) are now implemented inside the package, so the conflicting bundled assembly is gone and the clash can no longer occur. No public API or runtime/determinism behavior change for consumers.
- **Replays are now written uncompressed** — the bundled LZ4 compressor (`K4os.Compression.LZ4`) was removed together with its transitive `Unsafe` dependency. New replay files are somewhat larger but pull in no third-party dependency. **Replay files saved by earlier versions (LZ4-compressed) can no longer be loaded**.

## [0.3.5] - 2026-06-23

### Pre-game lobby consistency

- **Players now see each other the moment they join or leave the lobby** — until a match started, the room only became consistent once the game began: a player who had just joined saw only itself, players already waiting were never told someone new had arrived, and a player leaving the lobby went unnoticed by the rest. Each peer now receives the full roster as it joins and is notified of every later join and leave, so the lobby reflects who is actually present — together with their ready state and names — well before the game starts. Applies to both peer-to-peer and server-driven sessions.
- **A room no longer gets stuck when an unready player leaves** — if everyone else had readied up and the last unready player left, the room could end up all-ready with nothing left to trigger the start, so the only way out was for everyone to leave and try again. A departure from the lobby now re-checks the start condition, so the match begins as soon as the remaining players are all ready. The check is guarded so a player leaving mid-countdown can neither restart nor cancel a start already under way.

## [0.3.4] - 2026-06-22

### Hierarchical FSM — framework upgrade

- **Safer graphs by construction** — the builder now validates the whole state hierarchy up front (with runtime depth guards as a backstop), so a malformed graph fails at build time instead of misbehaving later.
- **Transition inheritance** — a parent state's transitions now apply to all of its children, evaluated leaf→root so a child can preempt its parent; per-state OnUpdate runs across the whole active chain. Shared "escape" transitions can live once on a parent instead of being repeated on every child.
- **Configurable decision/action values (`AIParam`)** — decisions and actions read their thresholds through a small value-source layer, so the same logic can be fed a constant or a per-entity/runtime value (e.g. bot difficulty) without rewriting it. Allocation-free. Build-time checks back it up: every referenced value must be wired to a source (a forgotten wiring fails at init rather than resolving to a silent zero at runtime), and the sources — including custom ones — are scanned for determinism, so one that would desync is caught at build rather than mid-match.
- **Multiple HFSMs per entity (Compound Agent)** — a single entity can now run several independent HFSM axes at once (e.g. movement vs. combat) on the shared manager, with guidance on how the axes arbitrate shared resources. The required host-component layout is verified at build time, so a misplacement that would corrupt FSM state can't ship.
- **Lifecycle & cleanup** — context-injected init + explicit teardown, idempotent registration, named transition priorities for the Brawler bot, and read-only queries that return a safe "no FSM" answer for an entity that carries none instead of throwing. Re-triggering an already-pending event is idempotent.

### Session driver — selectable dt source

- **dt source is now selectable per driver** — the session driver measured its per-frame dt from an engine-independent real-time clock. It can now also drive the session from the engine's own frame delta (Unity `Time.deltaTime` / Godot `_Process` delta), chosen via a single option. The default keeps the existing real-time behavior, so nothing changes unless the engine-frame mode is opted into; the explicit-tick path for headless/deterministic loops is unaffected. Applied identically to the Unity and Godot drivers.

### Serialization — reusable inline struct codec

- **`[KlothoSerializableStruct]`** — bundle a group of fields into a reusable `unmanaged` struct that serializes inline wherever it appears, including inside components. Define a common field group once (e.g. an embedded FSM state) and let the generator emit its codec/hash automatically. Round-trip, hash, and nesting tests added.

### Runtime — per-tick allocation cleanup

- **Trimmed garbage-collector pressure on the hot path** — several spots that quietly allocated a small object on every simulation tick (and again on every rollback re-simulation) now reuse a cached one instead. The biggest were the physics step's trigger callbacks and the server-driven client's per-tick input-resend copies; a per-tick input-cleanup step and a handful of low-frequency network lookups and event messages were tidied up the same way. No behavioral or on-the-wire change — purely fewer short-lived allocations, which means steadier frame times with fewer GC-induced spikes.

### Memory — singleton component storage

- **Singleton components no longer reserve room for the whole entity budget** — a component marked as a singleton only ever has one instance in a match (e.g. the shared random seed or the match-end state), yet its storage was sized for as many copies as the maximum entity count, just like an ordinary component — nearly all of it permanently unused. Singletons now reserve a single value slot while keeping the full-size entity lookup table, so any entity can still carry one. The saving is multiplied across every rollback snapshot the engine keeps. The on-the-wire format and the per-tick state hash are unchanged, so determinism, full-state sync, and replays are unaffected.

### Unity 2022.3 LTS compatibility

- **AI Navigation dependency pinned to 1.1.7** — the 2.0 line requires Unity 2023.1+, breaking the package's declared 2022.3 minimum; 1.1.7 is the latest 1.x that supports 2022.3 LTS.
- **Unity 2022 validation sample** — a `Samples/Unity2022` project on 2022.3.62f3 to verify the package imports and compiles on 2022 LTS.

### Packaging — assembly isolation

- **Bundled Unsafe.dll renamed to avoid a duplicate-assembly clash** — Unity dedups precompiled assemblies by file name, so another package shipping its own `System.Runtime.CompilerServices.Unsafe.dll` (e.g. Unity AI Assistant) could win and hide the Unsafe type, causing CS0103. The bundled DLL is renamed to `xpTURN.Klotho.Unsafe.dll` with Auto Reference off, referenced explicitly by Runtime and LiteNetLib.

### Inspector

- **`[Header]` attribute target fixed** — `[Header]` on `[field: SerializeField]` auto-properties is now `[field: Header]` so it binds to the backing field, restoring inspector header grouping.

## [0.3.3] - 2026-06-18

### Synchronization diagnostics & robustness

- **Mesh geometry folded into the static-geometry fingerprint** — the diagnostic fingerprint of the loaded static colliders hashed only each mesh collider's placement (position/rotation), not its actual shape. Two peers that loaded the same scene but ended up with differing mesh vertices or triangle winding produced an identical fingerprint, so a geometry-only divergence stayed invisible. The mesh's vertex and index content is now folded in (computed once when the mesh is set, allocation-free), so such a divergence surfaces at its source. The fingerprint is a log-only diagnostic outside the per-tick state hash and is not serialized — determinism, consensus, and the wire format are unaffected.
- **Server-driven reconnect no longer cut short by the full-state abort timer** — on a server-driven client, a pending full-state request runs a short abort countdown (~15s) as its own safety net. If the server dropped while that request was outstanding, the client also began its much longer reconnect attempt (~60s) — but the short abort fired first and ended the match, throwing away a reconnect that could still have recovered. The abort countdown is now suspended for the duration of a reconnect: a successful reconnect's incoming full-state resolves the request naturally, and only if the reconnect itself ultimately fails does the match terminate. Ordinary reconnect failures with no full-state request outstanding are still left to the game layer, unchanged.

## [0.3.2] - 2026-06-18

### Reliable command channel

- **One-shot commands get a dedicated reliable channel (server-driven)** — actions that must land exactly once yet aren't latency-sensitive (character spawn, and similar buy/surrender-type commands) used to compete for the same per-tick input slot as movement and leaned on a retry / collision-avoidance workaround to get through. In server-driven mode they now travel a separate channel: the client submits without picking a tick and the server assigns one authoritative execution tick, so the command applies exactly once, in a stable order, on every peer — never predicted or rolled back. A per-player sequence guard makes a resend harmless. Peer-to-peer keeps the existing path; spawn is the first command moved over.
- **Owning player decided by the authority on placement** — a reliable command's player is now taken from the server's validated connection mapping rather than the submitted payload. Previously two players' spawns both collapsed onto the same default id, so only one character appeared and the other was dropped as a duplicate; fixing it also cleared a spurious mismatch in the client's command reconciliation.
- **Reliable-retry collision check false positive** — the guard that stops the legacy retry path from stamping over an in-flight command also fired on the command's own last-attempt tick, suppressing the empty filler that keeps the per-tick quorum advancing and risking a stall rather than preventing a collision. The bad clause was removed, so the guard now blocks only a genuine future-tick collision.

## [0.3.1] - 2026-06-17

### Multi-room dedicated server — straggler lifecycle thread safety

- **Straggler state-machine concurrency fixes** — three races in the multi-room server's straggler handling, surfacing only under `MaxRooms >= 2` load. A per-cycle barrier was stored under every ready room id and then waited/disposed twice (`ObjectDisposedException` → process abort) — it is now a single shared instance disposed exactly once. A timeout marked *all* ready rooms as stragglers, including ones that finished in budget (tick stalls, inflated counts that could force-close healthy rooms) — only rooms that didn't complete this cycle are marked now. And teardown could tear down a room whose worker tick was still running — guarded so a straggler is never collected mid-update.
- **`EndRequested` cross-thread publication fence** — the room's end-request timestamp is written by the worker thread (match-end/abort) and read by the main thread (join validation) without a publication fence, so the reader could see a stale/torn value. Split into a volatile bool gate plus its backing fields, written gate-last / read gate-first, so the companion fields are always visible; the public property and callers are unchanged.

### Input command model

- **Unified per-tick input command (`PlayerInputCommand`)** — the keep-first regression meant a move command claimed each `(tick, playerId)` slot, so a same-tick attack or skill was silently dropped as a duplicate. Move, attack, and skill are now folded into one per-tick command (move axis + a button bitmask + aim/skill-slot), so a single tick can carry movement *and* an action. A prediction hook clears one-shot bits (jump/attack/skill) on repeat so only movement repeats during prediction; humans and bots both emit the unified command, and the three legacy command types were removed.

### Build & packaging hygiene

- **Brawler server fixture-copy glob fix** — a pre-existing path glob for the Brawler server's `Data` test fixtures copied to the wrong location; corrected.

## [0.3.0] - 2026-06-16

### Repository layout

- **Unity adapter layer neutralized to a top-level sibling of Godot~** — the Unity-specific adapter was moved out of the engine-neutral core to a top-level folder, equal in standing to the Godot adapter, so no platform code lives inside the neutral core. 141 files moved with full rename tracking; assembly names and references are unchanged, and the repo-layout docs were realigned.

### Synchronization safety-net fixes — 2nd review

#### Desync detection & recovery ladder

- **Desync anchor veto order-dependence + counter masking (D-F1)** — in 3+ player P2P, a desync could roll back to a tick a peer had already flagged as diverged (depending on message order), and a global desync counter let one peer's match reset it so the resync threshold was never reached. The rollback anchor now keeps a 1-step history so a mismatch can demote it, and the desync counter is tracked per-peer so any single peer can still escalate to resync.
- **Pending-rollback / chain-gap hash mis-send** — two paths broadcast a sync-hash for a tick that was about to be rewound (or while the verified chain was still behind), which a remote peer saw as a false desync and an unnecessary rollback. Both now defer the hash send until the tick is actually verified, so the corrected hash is sent exactly once.
- **Recovery-ladder rung 3↔4 time arithmetic** — at the corrective-reset-budget / abort boundary, a stale in-flight failure report could abort the match too eagerly, while a timeout-type persistent failure decayed the budget faster than it accrued so the abort was never reached. The exhausted-budget path now decides by divergence tick (stale pre-reset reports are absorbed), and the decay window is widened to the worst-case report cadence so a persistent failure still reaches abort.
- **Rollback FullState-cache + post-apply SyncHash invalidation** — after a rollback the host could serve a stale cached full-state, and after a resync the network layer kept pre-reset peer hashes that produced false mismatches. The rollback now invalidates the full-state cache and a resync clears the stale per-tick peer hashes. (A minor early-game tick-0 anchor case is deferred.)
- **FullStateResync verified-chain starvation** — after a desync-triggered resync the requesting guest's verified chain could stall forever, because the resync path never re-supplied the input stream. The host now feeds catchup input batches to the resyncing peer and the guest ingests them, so the gap fills and the chain advances.
- **Residual low-risk fixes bundle (D-F10 · R-11 · Timescale)** — three single-site, behavior-neutral residuals from the post-G8 catalog: a full-state jump now clears orphan deferred check-tick entries that could otherwise cause a duplicate hash send or a small leak (D-F10); a late-join no longer completes on a corrective-reset broadcast, which would anchor catchup on the wrong tick (R-11, latent/defensive — the branch is currently unreachable); and the render clock now exposes its real drift-proportional convergence rate instead of a hardcoded 1.0, with no live consumer so behavior is unchanged (Timescale).

#### Server-Driven (SD) client

- **SD resync-path robustness** — three gaps on the Server-Driven client's full-state resync path, the SD counterpart of the P2P hardening. A lost resync response could leave the request flag stuck forever (a verified freeze) — the SD path now has its own timeout/retry that eventually fails the match locally. The two apply sites now honor the apply result (retry on a guarded skip, terminate on an unrecoverable hash mismatch). A currently-unreachable branch that didn't clear the flag is hardened as a guard against a future in-place-reconnect lifecycle.
- **SD input stamping/acceptance alignment (T-F4 · T-F7)** — on the SD client the local buffer (keep-first) and the server (last-write-wins) could keep different commands for the same tick, eating buttons and desyncing: an auto-injected empty could land on a real input's slot (T-F4), and a delay decrease could collapse several real inputs onto one tick (T-F7). The client now sends to the server only the command the local buffer actually kept, so both sides keep-first regardless of arrival order, with a server-side backstop that refuses to overwrite a stored real input with an empty.
- **SD fault-injection in-session reconnect** — the diagnostic disconnect→reconnect scenario did nothing on the SD client: the reconnect arm was wired only for the P2P service type, and the SD reconnect-completion path never restored the Playing phase. Both are fixed (an SD-specific arm + phase restore), unblocking SD measurement of the resync-robustness scenarios. Diagnostics-only; the normal reconnect path is unchanged.

#### Event system (pool / dispatch / exactly-once)

- **Shared EventPool engine-scoped ClearAll + spectator rollback diff truncation (E-3 · E-4)** — two single-site event defects. E-3: a full-state apply called a process-global pool clear, which in a multi-engine process (editor host+client, or a multi-room server) wiped other engines' pool tracking and stock — the redundant global clear is removed, since this engine's own buffer clear already covers it. E-4: a spectator rollback fired spurious event cancellations for its truncated prediction tail (a cancel→re-predict flicker) — a one-line guard skips that tail. Spectator-view only; P2P/SD are unaffected.
- **Match-end divergence policy: fire-forward backstop + state-based pause-grace gate (E-1-residual · E-7 · E-8)** — adopts a one-way "match-end fires forward, never un-fires" contract behind a new simulation state query. After a full-state restore the engine re-fires the match-end event once if the restored state is ended but it was never dispatched (recovering a match-end lost to a deep stall or a forward jump), and the pause-grace stop-injection gate is now state-based so a rollback that un-ends the match releases the gate without un-firing the latch.
- **Event pool Return leaks — gap-tick / replay-seek / SD-server-drop (E-5a · E-5b)** — three places raised events without returning them to the pool (a leak: pool-tracking growth in dev builds, per-event allocation in release). The SD gap-tick fill and the replay-seek re-simulation now open and drain the event collector and return the events, and the SD server's collector returns the regular events it drops. Events are output-only, so determinism is unaffected; an unused legacy collector was deleted.
- **Replay backward-seek watermark + dev-guard (E-6)** — after seeking a replay backward, synced events went silent (the dispatch watermark wasn't rewound) and a long backward seek spammed a dev-guard error. The seek now lowers the watermark and resets the event buffer (mirroring the spectator reset), so rewound playback re-dispatches correctly and the false errors stop.
- **Ring-wrap Synced dispatch guard (E-1)** — during a very deep P2P prediction stall the event ring could wrap, so a tick's synced events fired at the wrong tick and again at the real one (an exactly-once over-fire). Dispatch now skips any event whose stamped tick doesn't match the dispatch tick, so wrapped events fire exactly once at their real tick; normal play is unchanged. (The deeper under-fire loss inherent to the fixed-size ring is a known limit, covered by other backstops.)

#### Reconnect / late-join / disconnect

- **Reconnect/late-join catchup prediction reconcile** — a reconnecting or late-joining peer kept predicting an absent player's input, but the real input arriving via the catchup path was added without reconciling the misprediction, so the frozen state got promoted to verified and desynced. The catchup path now runs the same prediction-mismatch reconcile (rollback) as the normal receive path, with a resync fallback when the needed rollback is older than the snapshot window. (Smoke: zero desync after reconnect.)
- **Reconnect real-over-unsealed-empty overwrite (host → all P2P peers)** — a reconnecting player's real input was dropped when it landed on an unsealed empty placeholder the host had proactively filled, leaving that peer stuck on empty (a permanent divergence). A real input now overwrites an unsealed empty (with a rollback) on every peer, not just the host; a committed (sealed) slot still blocks it. (Smoke: gated drops fell to 0 on all clients.)
- **Cold-start reconnect late-join degradation** — in the diagnostic harness a returning guest could be misrouted as a late-join (saturating the roster and rejecting the next guest) because a stale prior network service sent a join message first. The harness now arms the in-session reconnect path directly so the returner sends a reconnect request first, matching production. Production is unaffected; the racy "live session on top of cold-start" combination is documented unsupported.
- **Graceful Reconnect on null credentials** — a reconnect attempt with no persisted credentials threw a null-reference instead of failing cleanly; it now reports a normal reconnect failure. Always-compiled hardening.
- **Late-join entity-id divergence** — a late-joining guest spawned its own character with a different entity id than its peers (an off-by-one that desynced every sync window), because the slot-creation gate keyed off the non-deterministic engine roster. It now keys off deterministic simulation state, so every node creates the slot exactly once. A state-determinism fix, unrelated to timing.
- **Late-join/reconnect guest timesync activation** — a late-join/reconnect guest never enabled its own frame-advantage throttle (only the normal start path did), so it never self-throttled — a behavior asymmetry purely by join path. Timesync is now enabled at the late-join/reconnect seed point. Local pacing only; no effect on determinism.
- **Quorum-miss presumed-drop watchdog hardening** — the watchdog could fire on a present, alive player and seal its slot with empty, amplifying a desync into a storm. It no longer self-releases on its own echoed fill (network arrivals only), the release condition is relaxed so a recovering peer isn't latched until the wall-clock timeout, and two false-positive thresholds are tightened. (Re-smoke: storm gone, single-resync convergence.)
- **Disconnected-peer empty-prediction** — during a disconnect window the guest predicted the departed player as repeat-last while the host filled empty, mismatching every tick and forcing a rollback each tick (visible stutter). A confirmed-disconnected peer is now predicted as empty, matching the host's fill, so no rollback fires. Speculative only; the verified chain and state hash are unchanged.
- **Guest-side disconnect awareness propagation** — in 3+ player P2P a guest had no way to learn another guest's drop, so it couldn't exclude that peer from the timing vote. The host now broadcasts roster transitions (disconnect/reconnect/leave) and guests mirror them, replacing the accidental reliance on a proxy-fill side effect. (Phase 1 of the frame-advantage exchange work.)
- **Quieter ChainBreak log during a disconnect window** — the per-tick chain-break warning spammed the log throughout a disconnect window; when every missing player is a confirmed-disconnected peer it now logs at debug instead of warning. Logging-only; no behavior change.

#### Timing / throttle / frame-advantage

- **Extra-delay lifecycle redesign — additive split + reactive server report** — reworks the adaptive input-delay so it stops ratcheting and racing. The delay is split into a server-authoritative baseline plus a client-reactive component; a server push now drains the reactive part instead of stacking on it, the reactive part de-escalates when conditions are stable, and the server/host absorbs a new client report (taking the max across peers in P2P). A clamp invariant is enforced and observability was added.
- **Frame-advantage real exchange + proactive disconnected-peer fill** — closes the timing-data-contamination series and removes the verified-chain trail during a disconnect. Each peer now piggybacks its own measured frame-advantage on the wire so the throttle recovers GGPO's one-way-delay cancellation (instead of a self-mirror), proxy-fills no longer pollute the timing vote, and the host fills a disconnected player's slots up to the input frontier so the chain stops trailing. **Wire format change — all clients must run the same build.**
- **P2P frame-advantage throttle revival (2-player) + companion fixes** — revives the voluntary slow-down throttle (a self-echo had collapsed the advantage estimate so a fast peer never slowed) and ships the two fixes it needs: the throttle no longer permanently latches (a wait is now a one-shot budget that always releases), and the advantage tick stays truthful across a full-state restore so a reconnecting guest isn't throttled to the cap.

### Synchronization safety-net fixes

- **P2P desync detection revived** — the local sync-hash was never stored, so hash comparison and the entire recovery ladder were dormant. The local hash is now stored and compared bidirectionally, with event-based anchor promotion.
- **Event ring trim removed** — a periodic trim wrapped the event ring and destroyed live events a few ticks old (corrupting rollback diffs and losing pending synced events). The ring now self-cleans at execution time, with dev guards added.
- **SD Hard-Tolerance deprecated** — the rejection deadline was structurally unreachable; the dead machinery was removed and the related config/enum kept as no-ops for wire compatibility.
- **Rollback/snapshot alignment** — fixed a retention off-by-one that made deep-rollback clamping dead, unified the snapshot-ring capacity, and clamped the SD prediction lead so it no longer overruns the ring.
- **FullState resync path hardening** — a retreat-guarded skip no longer masquerades as a successful apply (it re-arms the retry instead of wiping input history), post-apply hash mismatches now feed the escalation counter, duplicate desync reports for one tick count once, and the sync-check interval is clamped to stay within the rollback window.
- **Recovery ladder rungs 3–4 wired** — the ladder previously ended at rung 2 in live code. A guest→host failure report now drives a host-side corrective-reset budget, and exhausting it broadcasts a match-abort (opt-out available).
- **Synced-event divergence made observable** — a recovery rollback below the dispatch watermark could silently change already-fired synced history. A new divergence callback reports added/removed synced events (the exactly-once invariant is kept — nothing re-fires), with a match-end exception so the match can still end.
- **Timing/prediction minor fixes** — a batch of smaller fixes: the reject-tracking window now initializes correctly and shares the escalation cooldown; bounded back-scans; duplicate arrivals keep-first without a double pool-return; rollback resim runs in the resimulate stage; quorum checks by membership rather than count; and a failed self-test restores forward state and auto-disables after repeated failures.
- **Dead code & doc realignment** — removed an unused render-clock/EMA pair, fixed and exposed prediction-accuracy accounting, pooled the SD verified-batch list containers, and realigned the design and spec docs to the implementation.
- **BREAKING** — removed the never-fed engine-side snapshot store; simulations now own their rollback history and the engine queries them for the nearest restorable tick.
- **BREAKING** — the per-tick snapshot save joins the simulation interface, completing the snapshot-ownership unification, so non-ECS simulations that keep history can roll back on all paths. Implementations may no-op but must only expose ticks they can actually restore.
- **Command ownership contract documented + DEBUG diagnostic** — the single-owner rule for submitted commands was left unstated at the public surfaces and is now spelled out; a debug-only pool diagnostic rejects cross-thread, double, or foreign returns so misuse can't poison the pool.
- **Command lifetime/ownership unified** — one rule replaces the previous mixed scheme: a deserialized command has exactly one owner (the buffer if accepted, else the caller), and rejected arrivals are no longer pool-returned by the buffer. **BREAKING** — re-initializing the engine without stopping it now throws instead of silently double-subscribing.
- **Replay ghost network service removed** — a replay session wrongly attached a live network service to the main transport, polluting the server's RTT smoothing and leaking session messages into the replay engine. Replay sessions now run with no network service, plus a server-side guard that discards stale ping samples.

#### Docs & build hygiene

- **Documentation consistency + residual line re-alignment** — the final doc-consistency cleanup: realigned five design-doc sections to the implementation (clock offset is fixed at handshake; rung-2/3 state source; the host never self-escalates; the resync delta contract; event-ring self-clean), plus two trivial code touches (a comment-source fix and using the recording's tick interval during replay). Six items found to be live code defects rather than doc-only are tracked separately as future candidates.
- **Fault-injection salt field compiled unconditionally (editor/player layout parity)** — a fault-injection-only field compiled only under a build symbol caused an editor↔player serialization-layout mismatch (a player-build failure). The field is now always compiled (default, inert) while its behavior stays guarded, so the layout matches and runtime behavior is unchanged.

## [0.2.14] - 2026-06-10

### Godot physics tooling

- **FPStaticCollider exporter (IMP56)** — export Godot static colliders to `FPStaticCollider` `.bytes` (+ `.json` sidecar); converter and viewer wired as editor menu / FileSystem dock tools.
- **FPPhysics visualizer (IMP57)** — in-editor physics world overlay: debug panel, immediate-mode drawer, and world visualizer. Static collider viewer hardened (load robustness, HUD corner option).

### Samples & docs

- **GodotPolySample** — added test scenes + exported data.
- Docs — `PhysicsWorld.md` (deterministic physics overview), `PhysicsVisualizer.Godot.md`; adapter comments de-Unity'd; Installation/README touch-ups.

## [0.2.13] - 2026-06-09

### Godot NavMesh

- **Steep-slope traversal fix** — a ramp baked as one large triangle could be impassable (its Y-span exceeds the multi-floor threshold). Resolved data-side with no core change: re-bake with finer tessellation (`edge_max_length <= 3`).
- **Visualizer `Floor Y Thr` knob** — apply `MultiFloorYThreshold` live in the editor sim for diagnosis/tuning (editor-only; default 2.0, behavior unchanged unless raised).

### Packaging

- Moved the generated addon dist (`addons/klotho/`) to `dist/addons/klotho/` — it's a build artifact, not canonical source. Pure relocation; pack/deploy scripts updated.

## [0.2.12] - 2026-06-09

### Godot NavMesh tooling

- **NavMesh exporter** — `NavigationMesh` → `FPNavMesh` exporter; emits a `.bytes` payload plus a `.json` sidecar (shared `ToJson`).
- **Editor NavMesh visualizer** — load a NavMesh, run pathfinding, and simulate an agent in-editor.

### Godot Addon Packaging

- Renamed the addon DLL dir `bin/` → `lib/` so the prebuilt core/server DLLs are no longer dropped by default `bin` ignore filters during export/packaging.

## [0.2.11] - 2026-06-08

### Godot adapter parity

- **`GodotFlowSetupBuilderExtensions`** — adds `WithGodotDefaults()`: reads app version from `ProjectSettings` + injects `GodotDeviceIdProvider` via `WithHandshake` in one call; falls back to `"0.0.0"` when no version is set.
- **`KlothoSessionFlow.Logger` / `DeviceIdProvider` made public** — promoted from `internal` so cross-assembly Godot adapters can access them directly without re-passing as explicit parameters.
- **`GodotSessionFlowAsync` fix** — removed the explicit `logger` parameter from all join/reconnect methods; `flow.Logger` and `flow.DeviceIdProvider` are now referenced directly, matching `KlothoSessionFlowAsync` on the Unity side. Fixes `PlayerJoinMessage.DeviceId` always being empty.
- **Deterministic Geometry adapters** — added Godot conversion helpers for `FPRay3`, `FPPlane`, and `FPBounds3`.
  - `FPRay3`: tuple decomposition (`ToRay` / `ToFPRay3`) + `PhysicsRayQueryParameters3D` helper (`ToRayQuery`).
  - `FPPlane`: `ToPlane` / `ToFPPlane` — applies sign inversion (`Godot.Plane.D = −FPPlane.distance`; different equation convention, not a handedness issue).
  - `FPBounds3`: `ToAabb` / `ToFPBounds3` — maps `Godot.Aabb` Position=min-corner / Size=full-size layout.
- **`GodotKlothoLogger`** — adds `CreateDefault()`: `GodotLogSink` + `RollingFileSink` combined, defaulting to `ProjectSettings.GlobalizePath("user://logs")` (required for exported apps where relative paths are not writable).
- **Samples** — `GodotP2pSample` and `GodotSdSample` updated to use `KlothoFlowSetupBuilder` + `WithGodotDefaults()` and `GodotKlothoLogger.CreateDefault()`.

## [0.2.10] - 2026-06-07

### Fix

- `KlothoJsonContextMenu`: fixed `AddContextMenuItem` callback signature — `Callable.From(OnConvert)` wrapped a zero-argument method while Godot passes the selected paths array, causing an `ArgumentException`; changed to `Callable.From<string[]>` with a matching `Action<string[]>` signature.

## [0.2.9] - 2026-06-07

### Godot (.NET) support

- Godot view-layer adapter (`GodotEntityView`, `GodotEntityViewUpdater`, etc.) — opt-in view pooling, self-driven interpolation via `GodotSessionDriver`, `GodotSessionFlowAsync` join helpers, `GodotPlayerViewRegistry` (EVU auto-population), reconnect support, `EngineEventOneShot` port, `ErrorVisualState` desync blending, and Resource-based editor config assets.
- **GodotP2pSample** — standalone Godot 4 P2P sample (top-down 3D, file + console logging, export-safe asset loading).
- **GodotSdSample** — standalone Godot 4 ServerDriven sample; dedicated server moved to a sibling project `GodotSdSampleServer`.
- Klotho Godot addon (`addons/klotho/`) — stable script UIDs, no-op `EditorPlugin` (enable-able), DataAsset JSON→bytes editor tool, and `KlothoServer.dll` bundled for server builds.

### Fix

- Added fallback for `IDataAsset` `$type` mismatch across engine assembly names.
- `PlayerPrefsReconnectCredentialsStore`: switched JSON serializer from `JsonUtility` to Newtonsoft.Json.

### Docs

- Install guide split per engine (Unity / Godot) with server `.csproj` guidance.
- Official docs fully revised to reflect dual-engine support.

## [0.2.8] - 2026-06-03

### Packaging — flat layout (breaking)

- The framework package is promoted to the repository top level (`com.xpturn.klotho/`); the nested dev-project wrapper is gone. Samples now consume the package through a `file:` manifest reference to that single top-level package (no embedded copy).
- UPM install URL path changes to `?path=com.xpturn.klotho`. Dedicated-server csproj references the per-assembly projects under `com.xpturn.klotho/Server~/` directly.
- LICENSE files added.

### Session lifecycle — IKlothoSessionObserver is the only surface (breaking)

- `IKlothoSessionObserver` is now the single session-observation surface. The deprecated per-event `KlothoSession` state events and the per-mode `KlothoSessionFlow.On*SessionCreated` events are removed — session creation is observed through one `OnSessionCreated(session, SessionEntryKind kind)` callback (branch on `kind`).
- `Phase` / `AllPlayersReady` lifted onto the session facade; state transitions surface as `OnStateChanged` / `OnPhaseChanged` / `OnPlayerCountChanged` / `OnAllPlayersReadyChanged`.
- Session stop is idempotent through a single `OnSessionStopped` path; the driver's transient teardown guard is internal.

### Flow / role — unified entry (breaking)

- Guest join unified into a strategy-dispatched `JoinAsync(strategy, ...)`; `JoinP2PAsync` / `JoinServerDrivenAsync` are convenience overloads that delegate to it.
- Mode and local role resolved into a single `KlothoRole` (`P2PHost` / `P2PGuest` / `SdClient`).
- Join/reconnect reject reasons typed as enums (`JoinFailReason` / `JoinFailedException`, `ReconnectRejectReason`); guest join gains a `connectTimeoutMs`.
- The driver owns the main transport: it pumps it while idle and routes idle disconnects to `OnIdleDisconnected` (`BindTransport`); connect-attempt cancellation ownership moved into the flow.

### Builders & config

- `KlothoFlowSetupBuilder` for flow setup, with `WithReplaySave(path, dumpJson)` to declare the replay output path at build time.
- `RoomManagerConfigBuilder` for dedicated-server room config; `SimulationFactory` removed (the simulation is derived from the simulation config, e.g. `WithDerivedSimulation`). Per-room logging replaces the standalone simulation logger.
- `IKlothoEngine.InitFrame` added; samples read frames via `Engine.PredictedFrame.Frame` instead of an `EcsSimulation` downcast.

### Fixes

- ServerDriven reconnect was mis-routed as a late-join — the stale connection is now disposed on a failed handshake.
- ServerDriven client replay: the initial-state snapshot is persisted before recording starts.
- Server join-reject reason surfaced to the client via the disconnect payload.

### Docs

- `README.md` and `Docs/**` refreshed end-to-end for the flat layout and the consolidated session/flow API surface.

## [0.2.7] - 2026-05-31

### ECS — HFSMBuilder (IMP49)

- New fluent `HFSMBuilder` (`Runtime/ECS/FSM/`) replaces the manual array-of-structs HFSM graph with a `State/Default/To/OnEnter/OnUpdate/OnExit` chain. `Build()` validates the graph at registration and fails fast on structural defects (duplicate ids, dangling target/parent/defaultChild, default-not-set, dense `States[i].StateId == i`), runs a reachability BFS, and stably sorts each state's transitions by descending priority. Since the runtime evaluates transitions by array order (not the `Priority` field), the stable descending sort is what gives priority its meaning. Advisory findings (unreachable / duplicate priority / self-transition) warn via `IKLogger` by default and throw under strict.
- `BotHFSMRoot` converted to the builder (graph unchanged — transitions were already descending, so the sorted arrays match 1:1), keeping the `Has()` idempotency guard and decision/action instances.
- `HFSMBuilderTests`: synthetic-graph coverage for each structural throw, advisory warn-vs-strict, stable sort, and same-target transitions.

### Analyzer — DeterminismAnalyzer (DET002~004)

- First true `DiagnosticAnalyzer` in the `KlothoGenerator` DLL (existing ones are generator-embedded helpers). Surfaces determinism hazards at build time instead of waiting until replay/rollback desync. Rules (Category `KlothoGenerator.Determinism`, Warning): `KLOTHO_DET002` (float/double in a deterministic context), `KLOTHO_DET003` (non-deterministic API/type — `Mathf`, `Random`, `System.Math`, `DateTime`, float-backed `UnityEngine.Vector2/3/4`/`Quaternion`/`Matrix4x4`), `KLOTHO_DET004` (`UnityEngine.Time` wall-clock).
- Context gating (`CompilationStart` → `SymbolStart(NamedType)` → `OperationAction`): rules 002/003 fire only on types implementing a deterministic interface or inheriting a deterministic base; rule scanning for ref-`Frame` helper types is limited to their ref-`Frame` methods (covers `FPNavAvoidance`, `CombatHelper`, `BotFSMHelper`). The FP64 conversion boundary (`FromFloat`/`FromDouble`/`ToFloat`/`ToDouble`/`ToFP64`) exempts argument float-ness while DET003/004 still scan the argument subtree. Test/tool assemblies are skipped.
- Tests: `Tools/KlothoGenerator.Tests` (NUnit, manual analyzer driver) — 10/10 pass.

### Flow — StartHostAndListen single-entry host bootstrap

- `KlothoSessionFlow.StartHostAndListen` folds the `StartHost` + `HostGame` + `Transport.Listen` sequence into a single call with framework-side teardown, matching the guest path's single-call symmetry. Reads `MaxPlayers` from `sessionConfig` once and listens via `KlothoFlowSetup.Transport`. Listen-bind failure returns `null` (recoverable); other failures (`HostGame`/`CreateRoom`) `Stop()` then rethrow, so a half-started session is never orphaned.
- P2pSample implements `IKlothoSessionObserver` + wires `LifecycleObserver` so `session.Stop()` cascades to game-side teardown via `OnSessionStopped`; teardown converged into `StopGame()` (IsStopping-guarded). Brawler aligned to `StartHostAndListen`, preserving post-success `SendPlayerConfig` / menu transition. `GameDevAPI.md`: documents `StartHostAndListen`; marks `StartHost` as a low-level escape hatch.

### Logging — re-entrancy / shutdown hardening

- `CharBufferWriter`: per-thread reusable buffer switched from an always-shared `[ThreadStatic]` array to a rent/return pool. A re-entrant log on the same thread (e.g. an argument's `ToString` that logs) now finds the buffer already rented and allocates its own, so the outer message is never corrupted; the pool self-heals if a buffer is not returned (exception mid-format). The non-re-entrant path stays allocation-free.
- `RollingFileSink.Write`: drops the line when termination has begun (`_stopping`) instead of reopening a writer that would never be flushed or closed — prevents a file-handle leak and a stray log file when a write races with `Dispose`/`ProcessExit`.

### Samples

- **LoggingMelConsole** — new console sample (`Samples/LoggingMelConsole`) routing Klotho's `IKLogger` surface through a standard `Microsoft.Extensions.Logging` pipeline via `MelKLogger`, logging to both console and rolling files under `Logs/` with a ZLogger provider.
- **P2p/Sd HUD** — `P2pHud`/`SdHud` frame access lifted from the unsafe `((EcsSimulation)engine.Simulation).Frame` downcast to the typed `Engine.PredictedFrame.Frame` accessor, aligning the intro samples with Brawler's standard View pattern. Per-tick polling gains an explicit `Frame == null` guard; one-shot init swaps the cast only (frame presence is a hard precondition). Sim-side init casts preserved (authoritative write paths).
- **SdSample** — tick rate raised to 60Hz (`TickIntervalMs` 33 → 16, synced across server `simulationconfig.json` + client `SimulationConfig.asset`), halving per-tick input-stamp and remote-render latency from ~66ms to ~32ms at unchanged InputDelay/Interp ticks.

## [0.2.6] - 2026-05-30

### Dedicated server — project references

- New per-assembly server projects under `Server~/` that mirror the client asmdef boundaries (`LiteNetLib`, `xpTURN.Klotho.Logging` / `.Runtime` / `.Gameplay` / `.LiteNetLib`, and a `KlothoServer` aggregate holding the server-only helpers), as an alternative to source-sharing via `KlothoServer.Core.props`. Server helpers (`ConfigPathResolver` / `SessionConfigLoader` / `SimulationConfigLoader`) moved into `KlothoServer/`. Existing `.props`-based builds unchanged.
- With Klotho split across referenced assemblies, registration runs through `[ModuleInitializer]` (fires only once an assembly loads). New `KlothoServerBootstrap` loads every Klotho/game assembly from the deploy directory and runs warmups before any factory is built — a directory scan (not a reference walk, since the compiler drops references to assemblies whose types are never used directly). Assumes a multi-file, untrimmed deploy.
- `BrawlerDedicatedServer` migrated to ProjectReferences + `KlothoGenerator` analyzer; `Program.cs` calls `KlothoServerBootstrap.Initialize("Brawler")` at startup. Verified: build clean, `--test` suite passes (79 tests, 0 failures).
- `DeterminismVerification` migrated from ~50 lines of hand-listed source includes to ProjectReferences (Runtime + Logging only — no networking, so no KlothoServer/Gameplay/transport); `Program.cs` calls `WarmupRegistry.RunAll()`. Verified: determinism run passes (3 seeds × 10k ticks + seed-42 self-verify).
- `SdSample` embedded Klotho synced to the same mirror layout; `SdSampleServer` migrated to ProjectReferences with `KlothoServerBootstrap.Initialize("SdSample", "xpTURN.Samples")`. Verified: build clean, server starts and warmup serializes all registered commands/messages with no errors.

### Docs

- Dedicated-server guidance updated from props source-sharing to project references.

## [0.2.5] - 2026-05-30

### Sample — P2pSample

- New minimum P2P sample under `Samples/P2pSample/` — a 2-player sumo match (cube-on-plane, WASD move, push-off-edge respawn, 60s GameOverEvent). Independent Unity 6.3 project sibling of `Klotho/`, consumes `com.xpturn.klotho 0.2.4` via the same UPM git URL that external users would use (`?path=Klotho/Packages/com.xpturn.klotho#v0.2.4`). Game-side LOC ≈ 795 across 15 files (Sim 7 / View 8) — ~66% the size of Brawler with the same deterministic-core + view-bootstrap pattern. Visuals use Unity built-in primitives only (Cube / Plane) — no external assets.
- Documentation: [`Samples/P2pSample/README.md`](Samples/P2pSample/README.md) (4-step quick start) and [`Docs/Samples/P2pSample.md`](Docs/Samples/P2pSample.md) (architecture walkthrough + common pitfalls). README "Optional samples" anchor updated.
- Common pitfalls surfaced while building this sample (now documented in `Docs/Samples/P2pSample.md` §6): Synced events dispatch via `engine.OnSyncedEvent` (not `OnEventConfirmed`); `session.HostGame(...)` is mandatory after `flow.StartHost(...)` to activate host role; `[KlothoOrder(N)]` is required on every DataAsset field (else generator skips serialization → `.bytes` truncated to header); JoinP2PAsync cancellation does not unwind LiteNetLib peer registration, so a re-entry guard is needed; `AllPlayersReadyChanged` is host-only — guest UI must derive from `SessionPhase` instead.

### Sample — SdSample

- New minimum **ServerDriven** sample under `Samples/SdSample/` — the dedicated-server sibling of P2pSample: same 2-player sumo game, but a Unity client + a minimal .NET 8 dedicated server (`Server/`). `Sim` deterministic code is reused from P2pSample (renamespaced); the server `.csproj` source-shares the same `Sim/*.cs` via the package's `Server~/KlothoServer.Core.props` (KlothoGenerator single-compilation), and uses `RoomManager(MaxRooms=1)` + `RoomRouter` + `ServerLoop`. Client uses `JoinServerDrivenAsync` (no local host), `Mode=ServerDriven`. Game-side LOC ≈ 916 (Sim 292 / Client View 540 / Server 107). Verified: server 1 + 2 clients, server-authoritative + client prediction, per-component hash match (deterministic), WASD move, fall-off respawn, 60s GameOver clean shutdown.
- Documentation: [`Samples/SdSample/README.md`](Samples/SdSample/README.md) (server + 2 clients quick start) and [`Docs/Samples/SdSample.md`](Docs/Samples/SdSample.md) (architecture + SD-specific gotchas). README "Optional samples" anchor updated.
- SD-specific pitfalls surfaced reusing a P2P game on a server topology (documented in `Docs/Samples/SdSample.md` §5): the SD client skips `OnInitializeWorld` (boots from the server FullState), so callbacks must not depend on state cached there — `OnPollInput` dropped all input via a stale `_engine` guard (SG11), and the static ground registered there was missing on the client → landing-tick desync, fixed by registering statics in `RegisterSystems` which runs on every peer (SG14); SD network playerIds are 1-based, so entity spawn / id mapping must match `MoveCommand.PlayerId` (SG12); the match-end Synced event must implement `IMatchEndEvent` or the server never drains (SG13).

### Logging — AsyncEvent flush (opt-in)

- `RollingFileSink` gains an opt-in `KFlushMode` (`PerLine` default — unchanged behavior; `AsyncEvent` — event-driven background-thread flush). `AsyncEvent` removes the per-line flush syscall from the hot path and coalesces bursts into a single flush, while a unified termination path (`Dispose` / `ProcessExit` / `DomainUnload`) drains the tail on graceful exit. Exposed via `KRollingFileOptions.FlushMode` / `AddRollingFile`.
- Dedicated server (`Tools/BrawlerDedicatedServer`) now selects `AsyncEvent` for its rolling file log.

### Diagnostics — static collider fingerprint (IMP48)

- Regression guard for the SD client static-ground-missing desync: static colliders are not part of the state hash, so the omission used to surface only as a downstream dynamic-body desync. A low-cost `FPHash` fingerprint (collider count + per-collider fields) is now logged at boot (`[Physics][StaticGeometry] boot: count=N fp=0x...` — a server-vs-client diff reveals a `count=0` omission) and in the desync dumps. Core state hash / snapshot serialization unchanged.
- `FullStateResponseMessage` gains a `StaticFingerprint` field — the server self-populates it on every FullState send and the client compares on receive, logging `[KlothoEngine] Static geometry mismatch: ...` at join (before the desync, pointing at the cause); `0` is a "not provided" sentinel, logged once per divergence episode. No interface / delegate / `ApplyFullState` signature changes; `IStaticColliderService` gains `GetStaticFingerprint()`.
- Verified (Brawler SD): normal match server = client fingerprint match with zero false positives; with the client static dropped, the mismatch `KError` fires at the join tick ahead of the first `Determinism failure`.

## [0.2.4c] - 2026-05-29

### Fix — Logging file sink

- `RollingFileSink`: per-line flush + `ProcessExit` hook — logs immediately visible, Unity-client quit-time tail loss fixed.

## [0.2.4] - 2026-05-28

### Logging — IKLogger transition (breaking)

- ZLogger + `Microsoft.Extensions.Logging` dependencies fully removed → in-house `xpTURN.Klotho.Logging` (`IKLogger` + `KLogHandler{Trace,Debug,Information,Warning,Error,Critical}` ref-struct interpolated handlers + `KInformation` / `KDebug` / `KWarning` / `KError` extension methods + `UnityDebugSink` / Rolling-File sink). Core stays zero external-logging dependency with `noEngineReferences: true`.
- Optional MEL interop: `Plugins~/Logging.Mel` adapter (`xpTURN.Klotho.Logging.Mel`) — activates when the consumer provides `Microsoft.Extensions.Logging.Abstractions` DLL. Exposed through the UPM "Import Sample" mechanism.
- Game-side call migration: `_logger?.ZLogInformation(...)` → `_logger?.KInformation(...)` (same for other levels).

### Packaging — IMP47 UPM (breaking layout)

- Framework relocated to an embedded UPM package (`com.xpturn.klotho`) at `Klotho/Packages/com.xpturn.klotho/` (`Runtime`, `Editor`, `Plugins/Analyzers`, `Prefabs`, `Plugins~/Logging.Mel`, `Server~`). asmdef GUIDs preserved + `.meta` files moved alongside sources — cross-asmdef references remain intact.
- Dev project flattening: `Assets/Klotho/{Samples/Brawler, Samples/NavMesh, Tests, Benchmarks}` → `Assets/{Brawler, NavMesh, Tests, Benchmarks}` (the `Klotho/` namespace folder is gone).
- External install: open Unity Package Manager → "Add package from git URL..." → add `UniTask → Polyfill → Klotho` (`https://github.com/xpTURN/Klotho.git?path=Klotho/Packages/com.xpturn.klotho`) in order. New "Installation" section in README.
- Third-party source vendoring under `Runtime/ThirdParty/`: `LiteNetLib.v2.1.4` / `K4os.Compression.LZ4.v1.3.8` / `System.Runtime.CompilerServices.Unsafe.v6.1.2`. NuGetForUnity removed (`packages.config` is empty, core `precompiledReferences` are empty).
- Three debug/visualization prefabs (`EcsDebugBridge`, `FPPhysicsWorldVisualizer`, `FPStaticColliderVisualizer`) moved into the package's `Prefabs/`.

### Dedicated server build

- `Tools/Server/` → `Packages/.../Server~/`: `KlothoServer.Core.props` uses `$(MSBuildThisFileDirectory)`-relative paths so it works identically in embedded and PackageCache layouts. `ProjectReference KlothoGenerator.csproj` → `<Analyzer Include="...\Plugins\Analyzers\KlothoGenerator.dll" />` (consumer-compatible). ItemGroup consolidated into a single `Runtime/**/*.cs` glob with `Unity/` and `**/Json/**` excludes.
- Because the source generator requires source-sharing, a consumer dedicated server pulls all of Tier 1-3 (Runtime / Logging / Gameplay / LiteNetLib transport / ThirdParty) with a single `<Import Project="Packages\com.xpturn.klotho\Server~\KlothoServer.Core.props" />`. Two install patterns — (A) git submodule (recommended) or (B) PackageCache + `<KlothoPackageRoot>` — documented in the README "Dedicated server" section.

### Source generator

- `KlothoSerializationGenerator.ResolveProjectRoot` now recognizes the `/Packages/` marker in addition to `/Assets/` → moved core assemblies' `Tools/Generated/` debug-dump output restored. Consumer paths under `Library/PackageCache/com.xpturn.klotho@<hash>/...` match neither marker → `projectRoot=null` → emit skipped automatically (no PackageCache pollution on the consumer side).

### Docs

- `README.md` (Tech Stack / Repository Layout / new Installation / Dedicated server / Sample path), `Docs/BaseLibraries.md` (full rewrite — IKLogger / Vendored restructure), `Docs/Specification.md` (Directory Layout tree rewritten), `Docs/FEATURES.md`, `Docs/GameDevAPI.md`, `Docs/Navigation.md`, `Docs/SimulationConfigGuide.md`, and `Docs/Samples/Brawler.{md, E.Bootstrap, F.SceneNumbers, H.DedicatedServer, I.HowToRun}.md` updated end-to-end for the new package layout / flattening / IKLogger transition. Brawler.H gains a "Reference template" section (Brawler-vs-consumer mapping table). All 77 markdown links validated.

## [0.2.3] - 2026-05-25

- IMP-46 A: `INetworkServiceReceiver` (opt-in marker interface) — `ISimulationCallbacks` implementations declare this when they need the `IKlothoNetworkService` handle on host/guest entry. `KlothoSessionFlow.FireOnSessionCreated` dispatches it right after `OnSessionCreated` and before `InitialPlayerConfigFactory`, gated on session kind (Host/Guest) + non-null callbacks + `session.SimulationCallbacks is INetworkServiceReceiver recv`. Brawler `BrawlerGameController.OnHostOrGuestSessionCreated` no longer hand-calls `SetNetworkService`; `BrawlerSimulationCallbacks` drops its empty-body `SetNetworkService(IKlothoNetworkService _)`.
- IMP-46 B: `IKlothoEngine.IssueOnce(Func<ICommand> commandFactory, ReliabilityPolicy policy = null)` → `IReliableCommandHandle` — duplicate / past-tick reject escalation + retry-interval cooldown + empty-move collision avoidance absorbed into the framework `ReliableCommandTracker`. `ReliabilityPolicy.Default` (RetryIntervalTicks=20 / ExtraDelayStep=4 / ExtraDelayMax=40 / TreatDuplicateAsAck=true / TreatPastTickAsEscalation=true) matches Brawler's prior spawn invariant. `OnResyncCompleted` resets every outstanding handle's `LastAttemptTick=-1` automatically. FaultInjection `DropSpawnCommandPlayerIds` / `ForceSpawnRetryPlayerIds` hooks preserved inside the tracker (no game-side branching). Brawler `BrawlerSimulationCallbacks` spawn-retry boilerplate (~100 LOC) absorbed.
- IMP-46 C: `[KlothoDataAsset(typeId, AssetId = ..., Key = ...)]` named-arg + `IDataAssetRegistry.Get<T>()` / `TryGet<T>(out T)` / `GetByKey<T>(string)` / `TryGetByKey<T>(string, out T)` overloads — attribute `AssetId` auto-resolved + `(Type, string)` tuple key index. The generator (`DataAssetEmitter`) auto-emits `private readonly int _assetId` + `public int AssetId => _assetId` + `ctor(int)` + (single-instance assets only) parameterless `ctor() : this(AssetIdFromAttribute)`. `DataAssetMissingConstructor` rule disabled (the analyzer no longer raises it — the descriptor type itself remains in `DiagnosticDescriptors.cs` for source-level compatibility, but has zero callsites; full removal deferred to a separate cleanup); new `DA006 DataAssetMixedUserGenerated` diagnostic added in its place. `DataAssetContractResolver` uses `OverrideCreator` + `CreatorParameters.Clear/Add` to make Newtonsoft's ctor-branch behaviour explicit. Brawler 9 DataAsset ctor + `AssetId` getter boilerplate removed; 22 callsites across 6 assets migrated from magic-id `Get<T>(N)` to the parameterless `Get<T>()` overload.
- IMP-46 D: `IKlothoSession` exposes 11 new members — 5 convenience methods (`HostGame` / `JoinGame` / `LeaveRoom` / `SendPlayerConfig` / `SetReady`), 4 state events (`StateChanged` / `PhaseChanged` / `PlayerCountChanged` / `AllPlayersReadyChanged`), and 2 properties (`PlayerCount` / `IsStopped`) — game code now depends on the interface, not the concrete class. `IKlothoEngine` exposes `PredictedFrame` / `RenderClock` / `OnEventPredicted` / `OnEventConfirmed` / `OnEventCanceled` / `Logger` (previously concrete-only). `IKlothoSession.Engine` returns `IKlothoEngine` via explicit interface implementation (the concrete `KlothoSession.Engine` getter still returns `KlothoEngine` for source-level backwards compatibility) — game code that depends on `IKlothoSession` now gets `IKlothoEngine` directly without a cast. Brawler `BrawlerSimulationCallbacks` / `BrawlerViewSync` / `GameHUD` / `BotFSMHelper` can drop the `ILogger` ctor param (escape hatch — direct `KlothoLogger.CreateDefault` storage — retained).
- IMP-46 E: `EntityView` transform pipeline integrated at frame-time — the lerp + `ApplyTransform` + `UpdatePositionParameter` populate that lived in `InternalUpdateView` moves into `InternalLateUpdateView`, fused with the `_errorVisual.Tick` call so the read-before-tick order is preserved. In tick-rate < frame-rate environments this reflects every per-frame `PredictedAlpha` change in the transform and avoids stale-lerp stutter. `UpdatePositionParameter` zeros `ErrorVisualVector` / `ErrorVisualQuaternion` when `EnableSnapshotInterpolation` is set, so the verified-frame interpolation path doesn't double-correct the rollback delta. `EngineEventOneShot.Subscribe<TEvent>(engine, filter, onPlay, onCancel, lateGuard) → EngineEventSubscription` (sealed `IDisposable`) — Predicted+Confirmed dispatch `onPlay` when filter+lateGuard pass; Canceled dispatches `onCancel` when filter passes. Brawler `CharacterView` drops the no-op `ApplyTransform` override + `LateUpdate` + `SyncFromEntity` (144 → 102 LOC). `CharacterAnimatorViewComponent` / `CharacterActionVfxViewComponent` collapse their 3-way subscribe + `HandlePlay` 4-method pattern into a single `EngineEventOneShot.Subscribe` call. Four character prefabs (Warrior/Mage/Rogue/Knight) null out `_interpolationTarget` to preserve root-direct smoothing.
- IMP-46 F: `KlothoGenerator` auto-emits a `MessageTypeId` override for `[KlothoSerializable(MessageTypeId = (NetworkMessageType)N)]` when `N >= NetworkMessageType.UserDefined_Start` (200), even for raw-cast values outside the enum (`(NetworkMessageType){rawValue}`). Sub-200 enum-external values keep the prior behaviour (silent drop) so `(NetworkMessageType)0` default-value regressions stay blocked. `SerializableTypeInfo.MessageTypeRawValue (int?)` field added; `FactoryEmitter` includes raw-value messages in `MessageRegistry.Register`. The three id-bearing attributes — `[KlothoComponent]` / `[KlothoSerializable]` / `[KlothoDataAsset]` — gain XML doc-comments stating their id planes are mutually independent. Brawler `BrawlerReplayConfig` drops its hand-rolled `MessageTypeId` override + 4-line justification comment. `BrawlerPlayerConfig`'s generated `MessageTypeId` switches from `NetworkMessageType.UserDefined_Start` to `(NetworkMessageType)200` (literal-faithful). Wire bytes 200/201 unchanged — existing replay files remain compatible.
- IMP-46 G: `EcsSimulation.GetSystem<T>()` / `TryGetSystem<T>(out T)` / `GetSystems<T>(List<T> buffer)` added — type-match lookup over registered systems (T : class). `SystemRunner.Find<T>` / `FindAll<T>` are the internal helpers. Brawler `BrawlerSimSetup.PhysicsSystem` static property + 8 callsites demoted to a local `var physicsSystem`. `BrawlerSimulationCallbacks` stashes `_simulation` on `RegisterSystems` entry and resolves `PhysicsProvider` via `_simulation?.GetSystem<PhysicsSystem>()`. `TrapTriggerSyncTests` 3 callsites migrate from `BrawlerSimSetup.PhysicsSystem` to `sim.GetSystem<PhysicsSystem>()`.
- Fix (Reconnect): cold-start Reconnect broken on app relaunch — `LeaveRoom` unconditionally cleared the credentials store, and the normal `OnApplicationQuit` → `TeardownAll` → `Session.Stop` → `LeaveRoom` chain wiped persisted credentials on every quit. Added optional `bool keepReconnectCredentials = false` to `KlothoSession.Stop` / `KlothoSessionDriver.DetachAndStop` / `IKlothoNetworkService.LeaveRoom`; process-exit entry points (`Driver.OnDestroy`, `BrawlerGameController.TeardownAll`) pass `true`. Explicit cancel / reject paths clear credentials directly — unchanged.

- Sample (Brawler): `BrawlerSimulationCallbacks.cs` 330 → 250 LOC (spawn-retry boilerplate absorbed — meets the umbrella §9 ≤ 250 LOC target). `CharacterView.cs` 144 → 102 LOC (transform pipeline branching absorbed — 2 lines over the umbrella §9 ≤ 100 LOC target; the remainder is game-data cache + Renderer/Shield/Boost feedback toggling, outside the lift scope).

- Docs: `GameDevAPI.md` / `GameDevWorkflow.md` / `Specification.md` / `FEATURES.md` / `Brawler.md` / `Brawler.C.DataAssets.md` / `Brawler.B.Systems.md` / `Brawler.E.Bootstrap.md` updated for IssueOnce / ReliabilityPolicy / `IDataAssetRegistry.Get<T>()` 1-shot lookup / `IKlothoSession` 11-member surface / `EngineEventOneShot.Subscribe` / `EntityView` standard transform pipeline / `EcsSimulation.GetSystem<T>()` / `INetworkServiceReceiver` opt-in / attribute ID plane invariant.

## [0.2.2] - 2026-05-24

- IMP-45 A: `IKlothoModeStrategy` + `KlothoModeStrategy.Resolve(simCfg)` — per-mode dispatcher (P2P / ServerDriven 2 impls). Absorbs `_simulationConfig.Mode != ...` if-chain previously scattered across game-side `Start` / `OnBtnHost` / `OnBtnGuest` / `StartHost` / `JoinGameAsync` 5+ call sites.
- IMP-45 A: `KlothoSessionFlowAsync.JoinP2PAsync(transport, host, port, sessionCfg, ct)` / `JoinServerDrivenAsync(transport, host, port, roomId, sessionCfg, ct)` — mode-split join entry points. Old `JoinAsync(transport, host, port, preJoin, roomId, sessionCfg, ct)` marked `[Obsolete]` (forwarding shim retained; removal target IMP46 / 0.3.0).
- IMP-45 A: `KlothoSessionFlow.OnHostSessionCreated` / `OnGuestSessionCreated` / `OnReplaySessionCreated` / `OnSpectatorSessionCreated` — 4 mode-dispatched callbacks alongside the existing `OnSessionCreated`. Absorbs the `engine.IsReplayMode` / `engine.IsSpectatorMode` 2-flag mode-by-flag branching in game-side `OnFlowSessionCreated`.
- IMP-45 B: `KlothoSessionDriver.IsStopping` — external read of the in-flight teardown guard. Game side replaces its own `_isStopping` / `_teardownInvoked` duplicate flags with `if (_sessionDriver.IsStopping) return;`. `IKlothoSessionObserver.OnSessionStopped` invariant documented for the 2 entry paths (Driver.DetachAndStop / Session.Stop direct).
- IMP-45 C: `KlothoFlowSetup.InitialPlayerConfigFactory : Func<PlayerConfigBase>` — auto `SendPlayerConfig` on guest / reconnect paths (skipped on spectator / replay). Game-side `session.SendPlayerConfig(...)` 3-site duplicate (StartHost / JoinGameAsync / ReconnectAsync) removed.
- IMP-45 D: `KlothoSessionFlow.StartReplayFromFile(string path)` — 1-call file-to-session entry (absorbs `ReplaySystem.LoadFromFile` + `simConfig.Validate()` + `StartReplay`). Throws `xpTURN.Klotho.Replay.ReplayLoadException` on load failure.
- IMP-45 D: `KlothoFlowSetup.SpectatorTransportFactory : Func<INetworkTransport>` + `KlothoSessionFlowAsync.SpectateAsync(host, port, roomId, ct)` no-transport overload — library instantiates the spectator transport via the factory. Game-side `new LiteNetLibTransport(...)` inline removed from `StartSpectatorAsync`.
- IMP-45 D (breaking): `xpTURN.Klotho.Replay.ReplaySystem.LoadFromFile` signature changed — `bool LoadFromFile(string, out IReplayData)` → `void LoadFromFile(string)`; on success the loaded data is exposed via `CurrentReplayData`, on failure the method throws `xpTURN.Klotho.Replay.ReplayLoadException`. External callers should migrate to `flow.StartReplayFromFile(path)`; `flow.StartReplay(IReplayData, ISimulationConfig)` retained as the escape hatch for custom `IReplayData` sources.
- IMP-45 E: `KlothoSession.StateChanged` / `PhaseChanged` / `PlayerCountChanged` / `AllPlayersReadyChanged` — state-change events (replacing per-frame `UpdateStatus` 7-field polling). Backed by `KlothoEngine.OnStateChanged` + `IKlothoNetworkService.OnPhaseChanged` / `OnPlayerCountChanged` / `OnAllPlayersReadyChanged` on the service side.
- IMP-45 F: `FaultInjectionRuntime.AttachToSession` / `FaultInjectionLoader.TryLoadAndApply` / `FaultInjection` static collections — callable without `#if KLOTHO_FAULT_INJECTION` guard. Undefined builds return null / false / empty stub (library-internal reader bodies and `FaultInjection.Reset()` body retain their macro guards — release cost stays at zero). Brawler game-side 4 `#if` guards (+ 2 BrawlerSimulationCallbacks guards) removed.
- IMP-45 G: `LateJoinNotificationMessage` (NetworkMessageType=75) — host (P2P) / server (SD) broadcast to existing peers on mid-match late-join so they update `OnPlayerJoined` / `PlayerCount` for the joiner. Guest PlayerInfo baseline aligned (P2P `""` / SD `$"Player{id}"`); forged-sender guards (`P2P: !IsHost return`, `SD: peerId != 0 return`) + idempotency.
- IMP-45 H: Spectator player list surface — `ISpectatorService.PlayerCount` + `event OnPlayerCountChanged`; P2P/SD host LateJoin broadcast extended to `_spectators`; spectator-side `LateJoinNotificationMessage` receive handler; `KlothoSession.PlayerCount` unified getter (`NetworkService → SpectatorService → 0` fallback) + `KlothoSession.SubscribeStateForwarders` wires `_spectatorService.OnPlayerCountChanged → RaisePlayerCountChanged`.
- Sample (Brawler): `BrawlerGameController.cs` 886 → 858 LOC. Mode guards / teardown guards / PlayerConfig sends / Replay & Spectator entry points / per-frame Phase polling / FaultInjection `#if` guards all absorbed into the library. (The umbrella plan's `< 600 LOC` target was not met within IMP45 scope — remaining lines are core game logic [BrawlerSettings wiring, GameMenu state machine, data loading]; further reduction deferred to IMP46+.)
- IMP-43: `ISessionConfig` / `ISimulationConfig` realignment — 12 engine-internal fields (Reactive 6, Rollback 2, Resync 3, `CatchupMaxTicksPerFrame`) moved Session → Sim; 3 service-side fields (`LateJoinDelaySafety`, `RttSanityMaxMs`, `MinStallAbortTicks`) moved Sim → Session. Wire schema breakage in 5 messages — server/client must roll out together.
- IMP-43: `USessionConfig` ScriptableObject — Inspector-editable 16-field session config; `KlothoSessionSetup` mirror fields (11 props) removed in favor of a single `SessionConfig` reference. Brawler: `BrawlerSettings._maxPlayers` removed, `_sessionConfig` is the single SoT.
- IMP-44 A: `KlothoSessionDriver` (Runtime.Unity) — MonoBehaviour Update/Stop adapter with `PreSessionUpdate` / `PostSessionUpdate` / `Stopping` / `IdlePoll` hooks.
- IMP-44 B: `FaultInjectionRuntime` + `FaultInjectionHotkeyDriver` (Runtime.Unity, `#if KLOTHO_FAULT_INJECTION`) — RTT-spike / Disconnect schedule + F12 chain-stall hotkey lifted from sample.
- IMP-44 C: `KlothoSessionFlow` (Runtime.Core) + `KlothoSessionFlowAsync` (Runtime.Unity) — 5-entry-point builder (`StartHost` / `JoinAsync` / `ReconnectAsync` / `SpectateAsync` / `StartReplay`) with single `OnSessionCreated` event. Absorbs `KlothoSession.Create` / `KlothoSession.CreateSpectator` / `KlothoConnectionAsync` calls. `KlothoSpectatorAsync` deleted (BC break).
- IMP-44 D: Bootstrap helpers (Runtime.Unity) — `KlothoAutoReconnect.TryStart`, `KlothoLogger.CreateDefault`, `ReconnectRejectReason.ToDefaultMessage`.
- IMP-44 D.3: EditorBridge auto-wire — `INavMeshProvider` / `INavAgentProvider` / `IFPPhysicsProviderSource` optional `ISimulationCallbacks` interfaces; sample-side `ConnectPhysicsProvider` + `EcsDebugBridge.Register*` calls removed.
- IMP-44 hotfix bundle: StartReplay `_isStopping` reset; cold-start `ApplyFaultInjection` placement; spectator FI scope guard via `IsSpectatorMode`; `_simulationConfig.Mode` ScriptableObject mutation removed (Mode != P2P rejected with logged error); `OnDestroy` / `OnApplicationQuit` consolidated into single-shot `TeardownAll`; spectator detection via canonical `session.Engine.IsSpectatorMode`; `StopGame` `try/finally` + 5 entry-point reset removed; `OnBtnHost` / `OnBtnGuest` P2P-only guard.
- Framework: `UKlothoBehaviour` removed (unused adapter).
- Sample: `ResultScreen._panel` reset on next session start (prevents stale result screen on subsequent matches).

- Docs: `FEATURES.md` / `GameDevAPI.md` / `GameDevWorkflow.md` / `Specification.md` / `Brawler.md` / `Brawler.E.Bootstrap.md` / `README.md` updated for the new Mode strategy / split-Join entry points / 4-dispatch callbacks / Driver.IsStopping / `KlothoFlowSetup` factories / Session state events / FaultInjection macro-agnostic surface / LateJoin propagation / spectator player list.

## [0.2.0] - 2026-05-21

- IMP-41: Singleton component first-class support — `[KlothoSingletonComponent]` + `Frame.GetSingleton<T>` / `GetReadOnlySingleton<T>` / `TryGetSingleton<T>`; `Frame.Add` enforces one-carrier-per-frame via `ComponentStorageRegistry.TypeIdCache<T>.IsSingleton`.
- IMP-41: Built-in `RandomSeedComponent` (singleton, engine-injected at `Start`; restored via FullState on LateJoin / Reconnect / Spectator / Replay) replaces sample-side `GameSeedComponent`; Brawler `GameTimerStateComponent` migrated to singleton.
- IMP-41: `TransformComponent` marker-based prev-snapshot redesign — `PreviousInitialized` marker drives the `Frame.Add` auto-init hook and PreUpdate `SavePrev` pass; `Frame.RefreshPreviousTransform(entity)` covers post-Add ref-set paths. Sample-side `SavePreviousTransformSystem` removed.
- IMP-41 A-1: `KlothoConnectionAsync` lifted to `Assets/Klotho/Unity/` (Runtime.Unity); A-2: EVU `BindBehaviour` / `ViewFlags` 5-flag decision lifted to `EntityViewFactory` base; A-3: Replay `InitialStateSnapshot` auto-inject lifted to `Engine.StartReplay`; A-4: `IReconnectCredentialsStore` injected via `KlothoSessionSetup.CredentialsStore` (+ `AppVersion` / `DeviceIdProvider`); A-5: client-reactive PastTick / rollback-burst escalation lifted to `DynamicInputDelayPolicy` (thresholds in `SessionConfig`); A-6: `EndGracePolicy.Pause` `StopCommand` auto-injected by engine.
- IMP-41 B-1: `IKlothoSessionObserver` bulk-subscribed lifecycle (replaces per-event `+=` wiring across StartHost / JoinGame / Reconnect / StopGame); adds `OnSessionStopped`. B-2: `OnReconnectFailed(byte)` carries `ReconnectRejectReason` enum directly + `ReconnectFailedException.Reason` for cold-start paths. B-3: `KlothoSession.CreateSpectator(SpectatorSessionSetup)` + `KlothoSpectatorAsync.CreateAsync` — framework owns SpectatorService / two-config await / Engine+Simulation construction; game supplies `CallbacksFactory(simCfg, sessionCfg)`. B-4: `ClientShutdownGraceMs` scheduler routed through `KlothoSession.Update`. B-5: `PlayerViewRegistry<TView>` built into `EntityViewUpdater` (driven by `OwnerComponent` add/remove; events for local-view subscription).
- IMP-41: P2P spectator entry fix — unified spectator broadcast condition + `SpectatorAccept.LastVerifiedTick` derivation + `_lastVerifiedTick` default correction. Spectator bootstrap tick-race fix (framework-side gate) + `ItemSpawnSystem` defensive guard for unwritten singleton seed.
- IMP-42: Spectator EC activation — removed `_isSpectatorMode` guards on `CapturePreRollback` / `ComputeErrorDeltas` / Predict-under-Predicted; `HandleSpectatorUpdate` wires the EC pair only when a verified batch arrives.
- Framework: re-simulation invariant diagnostic guard extended to `DEVELOPMENT_BUILD` (was Editor-only). Pause-grace `StopCommand` auto-inject overwrite blocked + regression test. Brawler sample-system sync tests fixed for the new singleton-entity setup.
- Docs: `FEATURES.md` / `GameDevAPI.md` / `Specification.md` / `Brawler.md` / `Brawler.B.Systems.md` / `Brawler.E.Bootstrap.md` updated for the above lifts (singleton API, `IKlothoSessionObserver`, spectator path, `DynamicInputDelayPolicy`, `OnReconnectFailed(byte)`, `RandomSeedComponent` adoption, sample-side `SavePreviousTransformSystem` removal).

## [0.1.8] - 2026-05-18

- Updated LiteNetLib to [2.1.3](https://github.com/RevenantX/LiteNetLib/releases/tag/2.1.3); renamed `ConnectionRequest` → `LiteConnectionRequest` in `LiteNetLibTransport.OnConnectionRequest` to match the new interface signature.


## [0.1.7] - 2026-05-18

- IMP-40 (`KLOTHO_FAULT_INJECTION`-only): SD RTT-spike desync fix — per-peer FIFO clamp in `LiteNetLibTransport._delayedRecvMessages` resolves the fault-injection reorder bug (production transport unaffected).
- IMP-40: `ProcessVerifiedBatchCore` batch-start gap fill refactored to use `SimulateGapTickWithEmptyFallback` helper, closing a latent bug where missing players were not substituted with `EmptyCommand` (separate from the fault-injection fix above; surfaces in high-RTT predict-snapshot rollback paths).
- IMP-40: SD desync runtime alarm — `[SD][ResimGap]` `ZLogWarning` emits when a verified batch leaves resim behind `entry.Tick`; complemented by dev-only diagnostics (`[InputCollector][Reject]`/`[EmptySubst]`, `[SD][PredSource]`, `[CompHash][History]`). `ServerInit` component hash dump promoted to `ZLogInformation` so release builds still surface it.
- IMP-39: All-participants-spawned gate — introduced `SessionParticipantComponent`; engine writes deterministic participant slots into the frame at `Start()`.
- IMP-39: Normal-end lifecycle — `IMatchEndEvent`/`EndReason` + `OnMatchEnded` channel, grace-driven `Room` drain, wired into `BrawlerGameController`/`GameOverSystem`.
- IMP-39: Client match-end reaction — prediction-freeze path + `ClientShutdownGraceMs` (SessionConfig).
- IMP-39: `StopCommand`-based pause behavior — SD/P2P unified, handled in `PlatformerCommandSystem`.
- IMP-39: `SessionConfig` propagation across 17 fields (6 previously missing + Normal-join bug fix), aligned `GameStartMessage`/`LateJoinAcceptMessage`/`ReconnectAcceptMessage`.

## [0.1.6] - 2026-05-16

- IMP-38: Added `KlothoState.Aborted` — abnormal terminal state distinct from `Finished`; `IsEnded()` extension covers both terminal states.
- IMP-38: `AbortMatch(AbortReason)` API + `OnMatchAborted` event — surfaces ChainStallTimeout / StateDivergence / ReconnectFailed reasons; Brawler subscriber includes double-trigger guard.
- IMP-38: P2P chain-stall watchdog — `CheckChainStallTimeout()`; calls `AbortMatch(ChainStallTimeout)` when lag ≥ `MinStallAbortTicks` ( or reconnect timeout + 100 ticks).
- IMP-38: Corrective Reset — host broadcasts `FullStateKind.CorrectiveReset` via `TryCorrectiveReset()` on hash mismatch; `ApplyReason` enum drives retreat policy; `CorrectiveResetCooldownMs` (default 5 s) prevents broadcast storms; `OnMatchReset(ResetReason)` event for non-terminal recovery.
- IMP-38: Hash gate hardening — `ApplyFullState` blocks post-state application when localHash ≠ remoteHash; `OnHashMismatch(tick, localHash, remoteHash)` event; desync/resync telemetry counters (`ResyncHashMismatchCount`, `ConsecutiveDesyncPeak`, `ResyncRequestTotalCount`, `PostResyncDesyncCount`, `UnexpectedFullStateDropCount`) surfaced in `PresumedDrop` metrics log.
- IMP-38: Reconnect input gap recovery — reconnecting peer input injection changed from `JoinTick` to `LastSentTick + 1`; `IsPlayerInActiveCatchup()` guard suppresses presumed-drop false positives during reconnect catchup.
- IMP-38: `OnPendingWipe(tick, playerId, WipeKind)` event — tracks inputs and SyncedEvents wiped before chain verification; added `RelaySealDropCount` counter.
- DS: `--rtt-metrics` CLI flag for single/multi-room.

## [0.1.5] - 2026-05-13

- IMP-38: RTT distribution metrics from `ServerNetworkService` with `RttMetricsEnabled` runtime toggle; structured metrics for LateJoin/Reconnect extraDelay (game-level playerId); preserve RTT sample across warm Reconnect.
- IMP-38: Phase 2 — clamp policy + interface promotion; replaced `ApplyExtraDelay` bool flag with `ExtraDelaySource` enum.
- IMP-38: Phase 3 — dynamic InputDelay mid-match push + reactive fallback; server-driven `RecommendedExtraDelay` for LateJoin/Reconnect cold-start path; same-tick multi-cmd allowed in monotonic clamp; `avgRtt` clamped to sanity cap; `Sync` extra-delay seed buffered until engine subscribed and branched per `JoinKind` in `SDClientService`; skip `LagReductionLatency` tracker on Reconnect.
- IMP-38: P2P port of `RecommendedExtraDelay` — `IKlothoEngine.IsHost` + `OnChainAdvanceBreak` event; route `RecommendedExtraDelayUpdate` to engine on peers; host `PingPong` hook → dynamic-delay push smoother (full pipeline); guest reactive fallback redesigned from chainbreak-burst to rollback-amplitude (with overflow guard); RTT spike schedule driver + match-scoped metrics collector.
- IMP-38: P2P reconnect hardening — host self-wipe + chain-advance stall P0 fixes (forward gap fill); 3-peer reconnect defects from Phase 2-1 playtest; catchup batch silent drop (defect ④); bundle-based stale peer cleanup on reconnect (dropped `_pendingPeers` keep guard); catchup `InputDelay` window + `Connect` socket cleanup; diagnostic log pruning from reconnect/relay paths.

## [0.1.4] - 2026-05-09

- IMP-36: Unified single-room SD on `RoomManager` bootstrap; exposed drain phase counters and lifetime metric.
- IMP-37: Closed multi-match determinism leak — gated `DeterminismVerification` assembly behind `UNITY_INCLUDE_TESTS` (drops typeId 9000–9002 from runtime layout), skipped `OnInitializeWorld` on SD client to prevent double-init race, added per-component hash dump + pool counters for desync diagnostics.
- IMP-38: Bootstrap & recovery hardening across phases — hardened `InputDelayTicks` validation for SD (Phase 0), state-driven spawn query + resync reconciliation hook (Phase 1), bootstrap handshake removing structural first-tick race (Phase 2), command rejection feedback unicast (Phase 3), fault-injection infrastructure & scenario matrix. Follow-ups: route initial `FullState` through bootstrap path on countdown-skip clients; hybrid (Version + OwnerId) dedup for ghost view; escalate spawn cmd lead on `PastTick` reject.

## [0.1.3] - 2026-04-30

- IMP-35: 3-layer defense against malformed wire packets — L1 `MessageSerializer.Deserialize` try/catch + cache invalidation (overflow-safe boundary check), L3 `Room.DrainInboundQueue` try/finally (guaranteed buffer recovery + loop continuation), L2 server `_pendingPeers` atomicity + immediate disconnect on malformed/unknown payload (pending and regular dispatch). Minimal `ZLogWarning` traceability at 3 client-side wire-input sites.

## [0.1.2] - 2026-04-30

- IMP-32: `LiteNetLibTransport` connection key — constructor injection with `DefaultConnectionKey` constant fallback.
- IMP-33: Propagate disconnect reason via `INetworkTransport.OnDisconnected` — added 6-value `DisconnectReason` enum; `Listen`/`Connect` now return `bool` to surface startup failures immediately. Client handlers gate auto-reconnect to `NetworkFailure`/`ReconnectRequested` only.
- IMP-34: 64-bit `SessionMagic` with CSPRNG generation + device-binding on cold-start reconnect.
- Aligned spectator transport connection key with the main transport.
- Aligned `Connect` API deviceId with the provider pattern; added send-site logging.

## [0.1.1] - 2026-04-29

- IMP-30: Unified Engine `_playerCount` semantics — roster source-of-truth consolidated to `_activePlayerIds.Count`. Replaced `OnPlayerCountChanged` with `OnPlayerJoinedNotification`.
- IMP-31: Split Spectator RoomRouter capacity gate — separated into two layers: an absolute upper bound (DoS protection, `MaxPlayersPerRoom + MaxSpectatorsPerRoom`) and the spectator slot gate (`HandleSpectatorJoin`), resolving the regression where spectators were blocked once 4 players filled the room.
- Added `SessionConfig.MaxSpectators` + wired into `BrawlerDedicatedServer` single-room and multi-room paths (including expanded Listen capacity). Removed the `maxPlayers` CLI argument.

## [0.1.0] - 2026-04-26

- First release
