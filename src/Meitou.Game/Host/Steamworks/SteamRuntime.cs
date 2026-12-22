using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Meitou.Steam;

namespace Meitou.Game.Host.Steamworks;

/// <summary>
/// Meitou's own connection to the running Steam client, for what Kenshi's 2016 <c>steam_api64.dll</c> cannot do (docs/replication.md "## Steam"): the
/// client's library (<see cref="SteamClientFile"/>) is loaded, its <c>CreateInterface</c> gives <c>ISteamClient</c>, a pipe and the global user are made as
/// <c>SteamAPI_Init</c> does, and the interfaces of the versions below are asked for through <c>GetISteamGenericInterface</c>. A client without them
/// makes <see cref="TryStart"/> say why and return null. A thread takes the callbacks and the received messages until the runtime is disposed.
/// </summary>
sealed unsafe class SteamRuntime : IDisposable
{
    #region Start

    /// <summary>
    /// The <c>ISteamClient</c> versions tried, newest first (the slots used are the same in all of them).
    /// </summary>
    static readonly string[] ClientVersions = ["SteamClient023", "SteamClient022", "SteamClient021"];

    /// <summary>
    /// The <c>ISteamGameServer</c> versions tried, newest first.
    /// </summary>
    static readonly string[] GameServerVersions = ["SteamGameServer015", "SteamGameServer014"];

    /// <summary>
    /// The networking utilities interface's version.
    /// </summary>
    const string NetworkingUtilsVersion = "SteamNetworkingUtils004";

    /// <summary>
    /// <c>k_EAccountTypeAnonGameServer</c>: an anonymous dedicated game server account.
    /// </summary>
    const int AccountTypeAnonGameServer = 4;

    /// <summary>
    /// <c>k_unServerFlagActive</c>.
    /// </summary>
    const uint ServerFlagActive = 1;

    /// <summary>
    /// Kenshi's Steam App ID.
    /// </summary>
    const uint KenshiAppIdValue = 233860;

    /// <summary>
    /// <c>STEAMGAMESERVER_QUERY_PORT_SHARED</c>: disables Steam's separate query socket.
    /// </summary>
    const ushort QueryPortShared = 0xFFFF;

    /// <summary>
    /// <c>SteamServersConnected_t</c>.
    /// </summary>
    const int ServersConnectedId = 101;

    /// <summary>
    /// <c>SteamServerConnectFailure_t</c>.
    /// </summary>
    const int ServerConnectFailureId = 102;

    /// <summary>
    /// <c>k_ESteamNetworkingConfig_Global</c>.
    /// </summary>
    const int ConfigGlobalScope = 1;

    /// <summary>
    /// <c>k_ESteamNetworkingConfig_Int32</c>.
    /// </summary>
    const int ConfigInt32Type = 1;

    /// <summary>
    /// <c>k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable</c>.
    /// </summary>
    const int ConfigP2pIceEnable = 104;

    /// <summary>
    /// <c>k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Private</c>: allow direct LAN candidates while routing Internet peers through Steam Datagram Relay.
    /// </summary>
    const int DefaultGameServerIceEnable = 2;

    /// <summary>
    /// Environment variable overriding <see cref="DefaultGameServerIceEnable"/> (0 for relay-only, 2 for LAN-direct plus relay).
    /// </summary>
    const string IceEnableVariable = "MEITOU_STEAM_ICE_ENABLE";

    /// <summary>
    /// How long anonymous game server login waits for SteamServersConnected_t.
    /// </summary>
    static readonly TimeSpan GameServerLoginTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the anonymous login loop pauses between polls.
    /// </summary>
    const int LoginPollPause = 20;

    /// <summary>
    /// The matchmaking interface's version.
    /// </summary>
    const string MatchmakingVersion = "SteamMatchMaking009";

    /// <summary>
    /// The friends interface's version.
    /// </summary>
    const string FriendsVersion = "SteamFriends018";

    /// <summary>
    /// The utils interface's version.
    /// </summary>
    const string UtilsVersion = "SteamUtils011";

    /// <summary>
    /// How many times <see cref="DrainClosing"/> looks.
    /// </summary>
    const int ClosingRounds = 20;

    /// <summary>
    /// The milliseconds the thread waits when nothing came and there are no connections.
    /// </summary>
    const int IdlePause = 50;

    /// <summary>
    /// The milliseconds the thread waits when nothing came and there are connections.
    /// </summary>
    const int BusyPause = 1;

    /// <summary>
    /// The milliseconds <see cref="DrainClosing"/> waits between the looks.
    /// </summary>
    const int ClosingPause = 10;

    /// <summary>
    /// The client's <c>ISteamClient</c> and the user and pipe made on it.
    /// </summary>
    readonly SteamInterface _client;

    /// <summary>
    /// <c>ISteamGameServer</c> when running as a headless anonymous game server; null for the desktop Steam client.
    /// </summary>
    readonly SteamInterface _gameServer;

    /// <summary>
    /// The pipe to the client (<c>CreateSteamPipe</c>).
    /// </summary>
    readonly int _pipe;

    /// <summary>
    /// The global user connected on the pipe (<c>ConnectToGlobalUser</c>).
    /// </summary>
    readonly int _user;

    /// <summary>
    /// Ends the thread.
    /// </summary>
    volatile bool _stopping;

    /// <summary>
    /// The thread that takes the callbacks and the messages.
    /// </summary>
    readonly Thread _thread;

    /// <summary>
    /// Builds the runtime over a connected client or anonymous game server; <see cref="TryStart"/> and <see cref="TryStartGameServer"/> make them.
    /// </summary>
    SteamRuntime(SteamInterface client, int user, int pipe, nint library, SteamInterface sockets, SteamInterface gameServer = default)
    {
        _client = client;
        _gameServer = gameServer;
        (_pipe, _user) = (pipe, user);
        nint next = NativeLibrary.GetExport(library, "Steam_BGetCallback");
        nint free = NativeLibrary.GetExport(library, "Steam_FreeLastCallback");
        Callbacks = new SteamCallbackPump(pipe, next, free);
        Sockets = new SteamSockets(sockets);
        LocalSteamId = Sockets.LocalSteamId();
        Utils = new SteamCalls(Generic(client, user, pipe, UtilsVersion), Callbacks);
        Network = new SteamNetwork(Sockets, Callbacks);
        SteamInterface friends = gameServer.IsNull ? Generic(client, user, pipe, FriendsVersion) : default;
        SteamInterface matchmaking = gameServer.IsNull ? Generic(client, user, pipe, MatchmakingVersion) : default;
        Presence = new SteamPresence(friends, Callbacks);
        Lobbies = new SteamLobbies(matchmaking, Utils);
        _thread = new Thread(Pump) { IsBackground = true, Name = "Meitou.Steam", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>
    /// Connects to the running Steam client. Null, with <paramref name="skipped"/> saying why, when this process is not set up as Kenshi on Steam, the
    /// client or its library is not there, it refuses a pipe or a user (not running, not signed in), or it lacks the networking interface (an old client).
    /// </summary>
    public static SteamRuntime? TryStart(out string? skipped)
    {
        skipped = null;
        if (!SteamAppId.TryUseKenshi(Environment.CurrentDirectory, out skipped)) return null;
        if (SteamClientFile.Find(out skipped) is not { } path) return null;

        try
        {
            return Connect(path, out skipped);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or FileLoadException)
        {
            skipped = $"could not load the Steam client library ({e.Message})";
            return null;
        }
    }

    /// <summary>
    /// Connects to Steam as an anonymous headless <c>ISteamGameServer</c> using the redistributable <c>steamclient.so</c> (no running desktop Steam
    /// client required). Null, with <paramref name="skipped"/> saying why, when the App ID, library, login or networking interface is unavailable.
    /// </summary>
    public static SteamRuntime? TryStartGameServer(out string? skipped)
    {
        skipped = null;
        if (!SteamAppId.TryUseKenshi(Environment.CurrentDirectory, out skipped)) return null;
        if (SteamClientFile.Find(out skipped) is not { } path) return null;

        try
        {
            return ConnectGameServer(path, out skipped);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or FileLoadException)
        {
            skipped = $"could not load the Steam client library ({e.Message})";
            return null;
        }
    }

    /// <summary>
    /// Loads the library at <paramref name="path"/>, logs in an anonymous game server, configures SDR privacy and starts certificate fetch.
    /// </summary>
    static SteamRuntime? ConnectGameServer(string path, out string? skipped)
    {
        skipped = null;
        nint library = NativeLibrary.Load(path);
        var client = CreateClient(library);
        if (client.IsNull)
        {
            skipped = "the Steam client library has no ISteamClient of a version Meitou knows";
            return null;
        }

        int pipe = 0;
        int user = ((delegate* unmanaged[Cdecl]<nint, int*, int, int>)client.Method(3))(client.Pointer, &pipe, AccountTypeAnonGameServer);
        if (pipe == 0 || user == 0)
        {
            skipped = "the Steam library refused to create an anonymous game server user";
            return null;
        }

        SteamInterface gameServer = CreateGameServer(client, user, pipe);
        if (gameServer.IsNull)
        {
            skipped = "the Steam library has no supported ISteamGameServer version";
            ReleasePipe(client, pipe, user);
            return null;
        }

        if (!InitGameServer(gameServer))
        {
            skipped = "ISteamGameServer.InitGameServer failed";
            ReleasePipe(client, pipe, user);
            return null;
        }

        ConfigureGameServerNetworking(client, user, pipe);
        var sockets = Generic(client, user, pipe, SteamSockets.Version);
        if (sockets.IsNull)
        {
            skipped = $"the Steam library is too old: it has no {SteamSockets.Version}";
            ReleasePipe(client, pipe, user);
            return null;
        }

        // LogOnAnonymous (slot 6) starts an asynchronous login; wait for SteamServersConnected_t before creating listen sockets.
        ((delegate* unmanaged[Cdecl]<nint, void>)gameServer.Method(6))(gameServer.Pointer);
        if (!WaitForGameServerLogin(library, client, sockets, pipe, out skipped))
        {
            ((delegate* unmanaged[Cdecl]<nint, void>)gameServer.Method(7))(gameServer.Pointer);
            ReleasePipe(client, pipe, user);
            return null;
        }

        // Request an SDR auth certificate immediately (InitAuthentication, slot 22).
        ((delegate* unmanaged[Cdecl]<nint, int>)sockets.Method(22))(sockets.Pointer);
        return new SteamRuntime(client, user, pipe, library, sockets, gameServer);
    }

    /// <summary>
    /// Retrieves <c>ISteamGameServer</c> (<c>GetISteamGameServer</c>, slot 6 of <c>ISteamClient</c>).
    /// </summary>
    static SteamInterface CreateGameServer(SteamInterface client, int user, int pipe)
    {
        foreach (string version in GameServerVersions)
        {
            fixed (byte* name = SteamInterface.Utf8(version))
            {
                nint pointer = ((delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint>)client.Method(6))(client.Pointer, user, pipe, name);
                if (pointer != 0) return new SteamInterface(pointer);
            }
        }

        return default;
    }

    /// <summary>
    /// Calls <c>InitGameServer</c> (slot 0) and sets basic product metadata (slots 1-4).
    /// </summary>
    static bool InitGameServer(SteamInterface gameServer)
    {
        byte initialized;
        fixed (byte* version = SteamInterface.Utf8("1.0.0.0"))
        {
            initialized = ((delegate* unmanaged[Cdecl]<nint, uint, ushort, ushort, uint, uint, byte*, byte>)gameServer.Method(0))(
                gameServer.Pointer, 0, 0, QueryPortShared, ServerFlagActive, KenshiAppIdValue, version);
        }

        if (initialized == 0) return false;

        fixed (byte* product = SteamInterface.Utf8("kenshi"))
        fixed (byte* description = SteamInterface.Utf8("Meitou dedicated server"))
        fixed (byte* modDir = SteamInterface.Utf8("kenshi"))
        {
            ((delegate* unmanaged[Cdecl]<nint, byte*, void>)gameServer.Method(1))(gameServer.Pointer, product);
            ((delegate* unmanaged[Cdecl]<nint, byte*, void>)gameServer.Method(2))(gameServer.Pointer, description);
            ((delegate* unmanaged[Cdecl]<nint, byte*, void>)gameServer.Method(3))(gameServer.Pointer, modDir);
            ((delegate* unmanaged[Cdecl]<nint, byte, void>)gameServer.Method(4))(gameServer.Pointer, 1);
        }

        return true;
    }

    /// <summary>
    /// Sets ICE privacy (<c>P2P_Transport_ICE_Enable</c>, defaulting to LAN-only private candidates plus SDR) and starts SDR relay access.
    /// </summary>
    static void ConfigureGameServerNetworking(SteamInterface client, int user, int pipe)
    {
        var netUtils = Generic(client, user, pipe, NetworkingUtilsVersion);
        if (netUtils.IsNull) return;

        int iceEnable = DefaultGameServerIceEnable;
        string? configured = Environment.GetEnvironmentVariable(IceEnableVariable);
        if (int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) iceEnable = parsed;

        ((delegate* unmanaged[Cdecl]<nint, int, int, nint, int, void*, byte>)netUtils.Method(16))(
            netUtils.Pointer, ConfigP2pIceEnable, ConfigGlobalScope, 0, ConfigInt32Type, &iceEnable);
        // CheckPingDataUpToDate(1e10f) is the SDK inline implementation of InitRelayNetworkAccess().
        ((delegate* unmanaged[Cdecl]<nint, float, byte>)netUtils.Method(7))(netUtils.Pointer, 1e10f);
    }

    /// <summary>
    /// Pumps the in-process game server until Steam posts <c>SteamServersConnected_t</c>, fails or times out.
    /// </summary>
    static bool WaitForGameServerLogin(nint library, SteamInterface client, SteamInterface sockets, int pipe, out string? problem)
    {
        problem = null;
        var next = (delegate* unmanaged[Cdecl]<int, byte*, byte>)NativeLibrary.GetExport(library, "Steam_BGetCallback");
        var free = (delegate* unmanaged[Cdecl]<int, void>)NativeLibrary.GetExport(library, "Steam_FreeLastCallback");
        var runFrame = (delegate* unmanaged[Cdecl]<nint, void>)client.Method(19);
        var runSockets = (delegate* unmanaged[Cdecl]<nint, void>)sockets.Method(41);
        long started = Stopwatch.GetTimestamp();
        byte* message = stackalloc byte[24];
        while (Stopwatch.GetElapsedTime(started) < GameServerLoginTimeout)
        {
            runFrame(client.Pointer);
            runSockets(sockets.Pointer);
            while (next(pipe, message) != 0)
            {
                int callbackId = *(int*)(message + 4);
                byte* payload = *(byte**)(message + 8);
                int size = *(int*)(message + 16);
                int failure = callbackId == ServerConnectFailureId && payload is not null && size >= 4 ? *(int*)payload : 0;
                free(pipe);
                if (callbackId == ServersConnectedId) return true;
                if (callbackId == ServerConnectFailureId)
                {
                    problem = $"anonymous game server login failed (EResult {failure})";
                    return false;
                }
            }

            Thread.Sleep(LoginPollPause);
        }

        problem = $"anonymous game server login timed out after {GameServerLoginTimeout.TotalSeconds:0} s";
        return false;
    }

    /// <summary>
    /// Releases the local user and communication pipe on startup failure.
    /// </summary>
    static void ReleasePipe(SteamInterface client, int pipe, int user)
    {
        ((delegate* unmanaged[Cdecl]<nint, int, int, void>)client.Method(4))(client.Pointer, pipe, user);
        ((delegate* unmanaged[Cdecl]<nint, int, byte>)client.Method(1))(client.Pointer, pipe);
    }

    /// <summary>
    /// Loads the library at <paramref name="path"/> and makes the runtime over it. The library stays loaded for the life of the process: the client's
    /// own threads run in it.
    /// </summary>
    static SteamRuntime? Connect(string path, out string? skipped)
    {
        skipped = null;
        nint library = NativeLibrary.Load(path);
        var client = CreateClient(library);
        if (client.IsNull)
        {
            skipped = "the Steam client library has no ISteamClient of a version Meitou knows";
            return null;
        }

        int pipe = ((delegate* unmanaged[Cdecl]<nint, int>)client.Method(0))(client.Pointer);
        int user = pipe == 0 ? 0 : ((delegate* unmanaged[Cdecl]<nint, int, int>)client.Method(2))(client.Pointer, pipe);
        if (pipe == 0 || user == 0)
        {
            skipped = pipe == 0 ? "the Steam client gave no pipe (is it running?)" : "the Steam client has no signed-in user";
            return null;
        }

        var sockets = Generic(client, user, pipe, SteamSockets.Version);
        if (!sockets.IsNull) return new SteamRuntime(client, user, pipe, library, sockets);

        skipped = $"the Steam client is too old: it has no {SteamSockets.Version}";
        ((delegate* unmanaged[Cdecl]<nint, int, byte>)client.Method(1))(client.Pointer, pipe);
        return null;
    }

    /// <summary>
    /// The client's <c>ISteamClient</c> of the newest version it has.
    /// </summary>
    static SteamInterface CreateClient(nint library)
    {
        var create = (delegate* unmanaged[Cdecl]<byte*, int*, nint>)NativeLibrary.GetExport(library, "CreateInterface");
        foreach (string version in ClientVersions)
        {
            int code = 0;
            fixed (byte* name = SteamInterface.Utf8(version))
            {
                nint pointer = create(name, &code);
                if (pointer != 0) return new SteamInterface(pointer);
            }
        }

        return default;
    }

    /// <summary>
    /// The interface of <paramref name="version"/> (<c>GetISteamGenericInterface</c>, slot 12 of <c>ISteamClient</c>); null for one the client lacks.
    /// </summary>
    static SteamInterface Generic(SteamInterface client, int user, int pipe, string version)
    {
        fixed (byte* name = SteamInterface.Utf8(version))
            return new SteamInterface(((delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint>)client.Method(12))(client.Pointer, user, pipe, name));
    }

    #endregion

    #region Parts

    /// <summary>
    /// The callbacks of this runtime's pipe.
    /// </summary>
    public SteamCallbackPump Callbacks { get; }

    /// <summary>
    /// <c>ISteamNetworkingSockets</c>.
    /// </summary>
    public SteamSockets Sockets { get; }

    /// <summary>
    /// <c>ISteamUtils</c> and the results of asynchronous calls.
    /// </summary>
    public SteamCalls Utils { get; }

    /// <summary>
    /// The connections and listeners over <see cref="Sockets"/>.
    /// </summary>
    public SteamNetwork Network { get; }

    /// <summary>
    /// Rich Presence and the join requests of Steam's Join Game.
    /// </summary>
    public SteamPresence Presence { get; }

    /// <summary>
    /// Lobbies (<c>ISteamMatchMaking</c>).
    /// </summary>
    public SteamLobbies Lobbies { get; }

    /// <summary>
    /// The signed-in user's or anonymous game server's Steam id.
    /// </summary>
    public ulong LocalSteamId { get; }

    /// <summary>
    /// Whether this runtime uses an in-process anonymous <c>ISteamGameServer</c> instead of a desktop Steam client.
    /// </summary>
    public bool IsGameServer => !_gameServer.IsNull;

    #endregion

    #region Pump

    /// <summary>
    /// Takes the callbacks and received messages about every millisecond until the runtime is disposed.
    /// </summary>
    void Pump()
    {
        while (!_stopping)
        {
            if (IsGameServer)
            {
                ((delegate* unmanaged[Cdecl]<nint, void>)_client.Method(19))(_client.Pointer);
                Sockets.RunCallbacks();
            }

            int taken = Callbacks.Pump() + Network.Poll();
            if (taken == 0) Thread.Sleep(Network.IsIdle ? IdlePause : BusyPause);
        }
    }

    /// <summary>
    /// Stops the thread, closes the connections and listeners, leaves the lobby, clears Rich Presence and releases the pipe.
    /// </summary>
    public void Dispose()
    {
        if (_stopping) return;

        _stopping = true;
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));

        Lobbies.Dispose();
        Presence.Dispose();
        Network.Dispose();
        if (IsGameServer) ((delegate* unmanaged[Cdecl]<nint, void>)_gameServer.Method(7))(_gameServer.Pointer);
        DrainClosing();
        ((delegate* unmanaged[Cdecl]<nint, int, int, void>)_client.Method(4))(_client.Pointer, _pipe, _user);
        ((delegate* unmanaged[Cdecl]<nint, int, byte>)_client.Method(1))(_client.Pointer, _pipe);
    }

    /// <summary>
    /// Takes the callbacks the closing connections post for a moment, so the library has let go of their sockets before the pipe is released (it logs
    /// an assertion, and sends a crash report, when sockets are still open as it shuts down).
    /// </summary>
    void DrainClosing()
    {
        for (int round = 0; round < ClosingRounds; round++)
        {
            if (IsGameServer)
            {
                ((delegate* unmanaged[Cdecl]<nint, void>)_client.Method(19))(_client.Pointer);
                Sockets.RunCallbacks();
            }

            Callbacks.Pump();
            Thread.Sleep(ClosingPause);
        }
    }

    #endregion
}
