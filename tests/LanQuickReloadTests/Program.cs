using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

var gameDir = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, n) =>
{
    var p = Path.Combine(gameDir, n.Name + ".dll");
    return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
};
var modAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
if (args.Length == 4 && args[2] == "--read-rooms") VerifyColdProcess(modAssembly, args[3]);
else Run(modAssembly, args);


static void Run(Assembly mod, string[] paths)
{
    const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var reload = mod.GetType("Sts2LanConnect.Scripts.LanQuickReload", throwOnError: true)!;
    var method = reload.GetMethod("IsCurrentCheckpoint", s)!;
    Check(reload.GetField("CloseToMenu", s)!.GetValue(null) is MethodInfo { ReturnType: var type } && type == typeof(Task),
        "native pause-to-menu entry present");
    Check(reload.GetField("StartTime", s)!.GetValue(null) is FieldInfo { FieldType: var time } && time == typeof(long),
        "native run start-time field present");

    var tierSession = mod.GetType("Sts2LanConnect.Scripts.EasyTierSession", throwOnError: true)!;
    var shouldDrain = tierSession.GetMethod("ShouldDrainGuestLobbyQuit", s)!;
    bool Drain(bool host = false, bool stopping = false, NetError reason = NetError.Quit,
        bool selfInitiated = true, bool runInProgress = false) =>
        (bool)shouldDrain.Invoke(null, [host, stopping, reason, selfInitiated, runInProgress])!;
    Check(Drain() && !Drain(host: true) && !Drain(stopping: true)
        && !Drain(reason: NetError.Timeout) && !Drain(selfInitiated: false) && !Drain(runInProgress: true),
        "forwarding drain is restricted to a guest's own preparation-lobby Quit");

    var rejoin = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadRejoin", throwOnError: true)!;
    var prompt = rejoin.GetMethod("CanPromptForQuit", s)!;
    bool Prompts(NetError reason, long now, long expiry) => (bool)prompt.Invoke(null, [reason, now, expiry])!;
    Check(Prompts(NetError.Quit, 10, 11) && !Prompts(NetError.Quit, 11, 11)
        && !Prompts(NetError.Timeout, 10, 11) && !Prompts(NetError.InternalError, 10, 11),
        "quick rejoin accepts a fresh host Quit notice only, not expiry or generic failure");

    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    var notice = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadNotice", throwOnError: true)!;
    var kindType = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadNoticeKind", throwOnError: true)!;
    var tag = notice.GetField("Kind", fields)!;
    var recipient = notice.GetField("Recipient", fields)!;
    var token = notice.GetField("Token", fields)!;
    var accepts = notice.GetMethod("Accepts", fields)!;
    foreach (object kind in Enum.GetValues(kindType))
    {
        var message = (INetMessage)Activator.CreateInstance(notice, nonPublic: true)!;
        tag.SetValue(message, kind);
        recipient.SetValue(message, 73UL);
        token.SetValue(message, 42UL);
        var writer = new PacketWriter();
        message.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var roundTrip = (INetMessage)Activator.CreateInstance(notice, nonPublic: true)!;
        roundTrip.Deserialize(reader);
        bool Accepted(ulong local) => (bool)accepts.Invoke(roundTrip, [kind, local])!;
        Check(writer.BitPosition == 17 * 8 && reader.BitPosition == writer.BitPosition
            && roundTrip.Mode == NetTransferMode.Reliable && !roundTrip.ShouldBroadcast && !roundTrip.ShouldBuffer
            && Equals(tag.GetValue(roundTrip), kind) && Equals(token.GetValue(roundTrip), 42UL)
            && Accepted(73) && !Accepted(74), $"{kind}: native wire carries only recipient, nonce, kind and rejects another recipient");
        token.SetValue(roundTrip, 0UL);
        Check(!Accepted(73), $"{kind}: rejects a zero nonce");
    }

    var join = mod.GetType("Sts2LanConnect.Scripts.JoinFriendScreenPatches", throwOnError: true)!;
    var roomType = mod.GetType("Sts2LanConnect.Scripts.EasyTierRoom", throwOnError: true)!;
    var remembered = mod.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms", true)!;
    var stateProperty = remembered.GetProperty("Current", s)!;
    var empty = stateProperty.PropertyType.GetField("Empty", s)!.GetValue(null);
    var syntheticRoom = roomType.GetMethod("Create", s)!.Invoke(null, null);
    var remember = join.GetMethod("RememberJoinedRoom", s)!;
    remember.Invoke(null, [syntheticRoom]);
    Check(ReferenceEquals(join.GetProperty("LastJoinedRoom", s)!.GetValue(null), syntheticRoom)
        && join.GetMethod("JoinQuickReloadAsync", s) is not null,
        "quick reload and the manual last-room fallback use the same known room");

    var progress = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadProgress", true)!;
    var stageType = progress.GetNestedType("Stage", BindingFlags.NonPublic)!;
    var nextStage = progress.GetMethod("NextGuestRouteStage", s)!;
    string Next(string stage, bool local, bool handshake) =>
        nextStage.Invoke(null, [Enum.Parse(stageType, stage), local, handshake])!.ToString()!;
    Check(Next("GuestOpen", false, false) == "GuestOpen"
        && Next("GuestOpen", true, false) == "GuestFind"
        && Next("GuestFind", true, true) == "GuestHandshake"
        && Next("GuestHandshake", true, false) == "GuestHandshake"
        && Next("GuestReady", true, true) == "GuestReady"
        && Next("GuestWait", true, true) == "GuestWait",
        "passive Quick SL stages advance from EasyTier startup to lookup to native handshake without regressing");

    void Apply(string methodName, object room) => progress.GetMethod(methodName, s)!.Invoke(null, [room]);
    bool IsReconnect(object room) => (bool)progress.GetMethod("IsGuestReconnecting", s)!.Invoke(null, [room])!;
    var otherRoom = roomType.GetMethod("Create", s)!.Invoke(null, null)!;
    Apply("BeginGuest", syntheticRoom!);
    bool waitingOnly = !IsReconnect(syntheticRoom!);
    Apply("BeginGuestAttempt", syntheticRoom!);
    bool exactActiveAttempt = IsReconnect(syntheticRoom!) && !IsReconnect(otherRoom);
    Apply("NoteGuestReady", syntheticRoom!);
    Check(waitingOnly && exactActiveAttempt && !IsReconnect(syntheticRoom!),
        "Quick SL route timing applies only to the current room while an actual guest attempt is active");

    var resume = mod.GetType("Sts2LanConnect.Scripts.EasyTierResumeLobby", true)!;
    var markerMethod = resume.GetMethod("Marker", s)!;
    var marker = (string)markerMethod.Invoke(null, [syntheticRoom])!;
    var unrelatedRoom = roomType.GetMethod("Create", s)!.Invoke(null, null);
    var unrelatedMarker = (string)markerMethod.Invoke(null, [unrelatedRoom])!;
    var encode = (string)roomType.GetMethod("Encode", fields)!.Invoke(syntheticRoom, null)!;
    var find = join.GetMethod("FindRememberedRoom", s)!;
    stateProperty.SetValue(null, empty);
    Check(marker.Length == 32 && marker != unrelatedMarker && !encode.Contains(marker)
        && find.Invoke(null, [marker]) is null,
        "presence marker is not a room code and cannot identify an unknown guest room");
    remember.Invoke(null, [syntheticRoom]);
    Check(ReferenceEquals(find.Invoke(null, [marker]), syntheticRoom)
        && find.Invoke(null, [unrelatedMarker]) is null && find.Invoke(null, [encode]) is null,
        "only a known EasyTier room is discoverable through resumed Steam presence");
    const ulong member = 76561198012345002, anotherMember = 76561198012345003;
    var memberMarker = resume.GetMethod("MemberMarker", s)!;
    string BMarker = (string)memberMarker.Invoke(null, [syntheticRoom, member])!;
    string otherMember = (string)memberMarker.Invoke(null, [syntheticRoom, anotherMember])!;
    string wrongRoom = (string)memberMarker.Invoke(null, [unrelatedRoom, member])!;
    var findViaMember = join.GetMethod("FindRememberedRoomViaMember", s)!;
    Check(BMarker.Length == 32 && BMarker != marker && BMarker != otherMember && BMarker != wrongRoom
        && !encode.Contains(BMarker),
        "member resume tag is opaque and bound to the exact room and Steam identity");
    Check(ReferenceEquals(findViaMember.Invoke(null, [member, BMarker]), syntheticRoom),
        "original guest finds its remembered room from B without A's Steam friendship");
    Check(findViaMember.Invoke(null, [anotherMember, BMarker]) is null
        && findViaMember.Invoke(null, [member, marker]) is null
        && findViaMember.Invoke(null, [member, encode]) is null
        && findViaMember.Invoke(null, [member, wrongRoom]) is null,
        "wrong member, direct tag, unknown room and raw room code do not match B's item");

    stateProperty.SetValue(null, empty);
    var unlock = mod.GetType("Sts2LanConnect.Scripts.LanConnectHostFlow", true)!.GetMethod("DreadUnlocked", s)!;
    var dread = typeof(GameMode).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen", true)!;
    Check(unlock.ReturnType == typeof(bool) && dread.GetMethod("InitializeMultiplayerAsHost") is not null
        && dread.GetMethod("InitializeMultiplayerAsClient") is not null && dread.GetProperty("Lobby") is not null,
        "native Dread has separate host/client initialization and a multiplayer lobby");
    foreach (string name in new[] { "StandardLobby", "CustomLobby", "DailyLobby" })
        Check(resume.GetField(name, s)!.GetValue(null) is FieldInfo { FieldType.Name: "LoadRunLobby" },
            $"native {name} slot exposes load-lobby readiness");
    var full = resume.GetMethod("HasFullRoster", s)!;
    bool Full(ulong[] expected, ulong[] actual) => (bool)full.Invoke(null, [expected, actual])!;
    Check(Full([1, 2, 3], [3, 1, 2]) && !Full([1, 2, 3], [1, 2])
        && !Full([1, 2, 3], [1, 2, 2]) && !Full([1, 2, 3], [1, 2, 4]),
        "auto-ready host requires exactly the saved roster");

    var loadMenu = mod.GetType("Sts2LanConnect.Scripts.MultiplayerSubmenuPatches", true)!;
    var guide = loadMenu.GetMethod("IsLanRosterForSteamLoad", s)!;
    var remoteSlot = loadMenu.GetMethod("CanUseRemoteSlot", s)!;
    const ulong steamLocal = 76561198000000101UL;
    ulong[] sixLan = [1, ulong.MaxValue - 11, ulong.MaxValue - 22, 8391164, 8011567, 9051001];
    bool Guides(ulong[] ids, ulong local) => (bool)guide.Invoke(null, [ids, local])!;
    bool RemoteEnabled(bool active, bool save, bool host) => (bool)remoteSlot.Invoke(null, [active, save, host])!;
    Check(Guides(sixLan, steamLocal) && !Guides([steamLocal, steamLocal+1, steamLocal+2], steamLocal)
        && !Guides([1, steamLocal], steamLocal) && !Guides([1, 1, 2], steamLocal)
        && !Guides(sixLan, 0), "only a distinct LAN roster, including six players, gets the correct resume instruction");
    Check(RemoteEnabled(false, true, false) && RemoteEnabled(true, false, false)
        && !RemoteEnabled(false, false, false), "saved remote run remains clickable when native buttons are disabled");
    Check(loadMenu.GetField("RunSaveManagerField", s)!.GetValue(null) is FieldInfo
        && typeof(GameMode).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMultiplayerSubmenu", true)!
            .GetMethod("StartLoad", BindingFlags.Instance | BindingFlags.NonPublic) is not null,
        "native load guard has the actual v0.114.0 load target and save-manager field");

    typeof(ModelDb).GetMethod("Init", s, new[] { typeof(Type[]) })!.Invoke(null, new object[] { new[] { typeof(Ironclad) } });
    var id = ModelDb.GetId<Ironclad>();
    var cache = typeof(ModelIdSerializationCache);
    Seed("_categoryNameToNetIdMap", "_netIdToCategoryNameMap", "CategoryIdBitSize", id.Category);
    Seed("_entryNameToNetIdMap", "_netIdToEntryNameMap", "EntryIdBitSize", id.Entry);
    cache.GetField("_initialized", s)!.SetValue(null, true);
    typeof(ModelDb).GetMethod("InitIds", s)!.Invoke(null, null);

    var sixteen = Enumerable.Range(1, 16).Select(x => x == 1 ? 1UL : ulong.MaxValue - (ulong)x).ToArray();
    Check(Full(sixteen, sixteen.Reverse().ToArray()) && !Full(sixteen, sixteen[..^1])
        && !Full(sixteen, sixteen[..^1].Append(sixteen[0]).ToArray())
        && !Full(sixteen, sixteen[..^1].Append(666UL).ToArray()),
        "16 players: Quick SL only starts with every original player, no duplicate or replacement");
    foreach (int n in new[] { 2, 6, 9, 16 })
    {
        ulong[] ids = sixteen[..n]; // exercise 64-bit peer IDs, not just tiny test integers
        var save = new SerializableRun
        {
            StartTime = 117, SerializableRng = new() { Seed = "ABC123", Rngs = [] },
            SerializableOdds = new(), SerializableSharedRelicGrabBag = new() { RelicIdLists = [] },
            ExtraFields = new(), EventsSeen = [],
            Players = ids.Select(peer => new SerializablePlayer
            {
                NetId = peer, CharacterId = id, CurrentHp = 21, MaxHp = 40,
                Rng = new() { Rngs = [] }, Odds = new(), RelicGrabBag = new() { RelicIdLists = [] },
                ExtraFields = new(), UnlockState = new SerializableUnlockState { UnlockedEpochs = [], EncountersSeen = [] }
            }).ToList()
        };
        bool Match(long start, string seed, IEnumerable<ulong> peers) =>
            (bool)method.Invoke(null, new object[] { save, start, seed, peers })!;
        Check(Match(117, "ABC123", ids.Reverse()) &&
            !Match(116, "ABC123", ids) && !Match(117, "ABC124", ids) &&
            !Match(117, "ABC123", ids.Skip(1)) && !Match(117, "ABC123", ids.Skip(1).Append(999UL)),
            $"{n} players: accepts current save only; rejects wrong run/seed/roster");

        var rememberHost = resume.GetMethod("RememberHostedRoom", s)!;
        var forCheckpoint = resume.GetMethod("ForCheckpoint", s)!;
        rememberHost.Invoke(null, [syntheticRoom, save, 0]);
        Check(ReferenceEquals(forCheckpoint.Invoke(null, [save, 0]), syntheticRoom),
            $"{n} players: normal continue reuses the room of the same checkpoint");
        var selectRoom = resume.GetMethod("SelectReusableRoom", s)!;
        object? Select(object? quick, object? remembered, bool renew) =>
            selectRoom.Invoke(null, [quick, remembered, renew]);
        Check(ReferenceEquals(Select(null, syntheticRoom, false), syntheticRoom)
            && Select(null, syntheticRoom, true) is null
            && ReferenceEquals(Select(syntheticRoom, null, true), syntheticRoom),
            $"{n} players: explicit room renewal only skips remembered network; Quick SL keeps its active network");
        Check(save.Players.Select(p => p.NetId).SequenceEqual(ids) && save.StartTime == 117,
            $"{n} players: room selection leaves old save roster and checkpoint unchanged");
        save.SerializableRng.Seed = "OTHER";
        Check(forCheckpoint.Invoke(null, [save, 0]) is null,
            $"{n} players: different saves never reuse an older room");
        save.SerializableRng.Seed = "ABC123";
        Check(forCheckpoint.Invoke(null, [save, 1]) is null,
            $"{n} players: changing save profile cannot reuse an older room");

        var message = new ClientLoadJoinResponseMessage
        {
            serializableRun = save,
            playersAlreadyConnected = ids.Select(peer => new LoadRunLobbyPlayer
            { id = peer, isModded = true, isReady = peer == 1 }).ToList()
        };
        var writer = new PacketWriter();
        // Avoid Godot-native logging from PacketWriter growth in this CLI-only fixture.
        typeof(PacketWriter).GetProperty("Buffer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(writer, new byte[64 * 1024]);
        message.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var received = new ClientLoadJoinResponseMessage();
        received.Deserialize(reader);
        Check(reader.BitPosition == writer.BitPosition && received.serializableRun?.StartTime == 117 &&
            received.serializableRun.SerializableRng.Seed == "ABC123" &&
            received.serializableRun.Players.Select(p => (p.NetId, p.CurrentHp)).SequenceEqual(ids.Select(i => (i, 21))) &&
            received.playersAlreadyConnected!.Select(p => (p.id, p.isReady)).SequenceEqual(ids.Select(i => (i, i == 1))),
            $"{n} players: native resume packet preserves full checkpoint roster, readiness and HP ({writer.BytePosition} bytes)");
        if (n == 16)
        {
            var rejoinPacket = new ClientRejoinResponseMessage { serializableRun = save };
            var rejoinWriter = new PacketWriter();
            typeof(PacketWriter).GetProperty("Buffer", fields)!.SetValue(rejoinWriter, new byte[64 * 1024]);
            rejoinPacket.Serialize(rejoinWriter);
            var rejoinReader = new PacketReader();
            rejoinReader.Reset(rejoinWriter.Buffer.AsSpan(0, rejoinWriter.BytePosition).ToArray());
            var decoded = new ClientRejoinResponseMessage();
            decoded.Deserialize(rejoinReader);
            Check(rejoinReader.BitPosition == rejoinWriter.BitPosition
                && decoded.serializableRun!.Players.Select(p => p.NetId).SequenceEqual(ids),
                "16 players: native rejoin response preserves full checkpoint roster");
        }
    }

    string directory = Path.Combine(Path.GetTempPath(), "sts2-room-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(directory);
        var storeType = mod.GetType("Sts2LanConnect.Scripts.EasyTierRoomStore", true)!;
        var envelopeType = mod.GetType("Sts2LanConnect.Scripts.RoomCodeEnvelope", true)!;
        var store = storeType.GetMethod("Local", s)!.Invoke(null, null)!;
        remembered.GetMethod("Load", s)!.Invoke(null, [store]);
        Check((bool)remembered.GetProperty("PersistenceLocked", s)!.GetValue(null)!,
            "managed room vault starts locked before passphrase unlock");
        var older = roomType.GetMethod("Create", s)!.Invoke(null, null)!;
        var newer = roomType.GetMethod("Create", s)!.Invoke(null, null)!;
        roomType.GetProperty("RelayKey", fields)!.SetValue(older, "0123456789abcdef");
        roomType.GetProperty("RelayKey", fields)!.SetValue(newer, "fedcba9876543210");
        string checkpointHex = new('a', 64);
        remembered.GetMethod("SetHost", s)!.Invoke(null, [checkpointHex, older]);
        join.GetMethod("RememberJoinedRoom", s)!.Invoke(null, [older]);
        join.GetMethod("RememberJoinedRoom", s)!.Invoke(null, [newer]);
        var inMemory = storeType.GetMethod("Read", fields)!.Invoke(store, null)!;
        Check(ReferenceEquals(inMemory.GetType().GetProperty("Host")!.GetValue(inMemory), older)
            && ((Array)inMemory.GetType().GetProperty("Guests")!.GetValue(inMemory)!).Length == 2,
            "in-memory EasyTierRoomStore tracks host and remembered guest rooms while locked");

        const string vaultPassphrase = "fixture-vault-passphrase-020";
        bool shortRejected = false;
        try { envelopeType.GetMethod("Create", s)!.Invoke(null, ["too-short"]); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
        { shortRejected = true; }
        Check(shortRejected, "short room vault passphrase is rejected");

        string olderCode = (string)roomType.GetMethod("Encode", fields)!.Invoke(older, null)!;
        string newerCode = (string)roomType.GetMethod("Encode", fields)!.Invoke(newer, null)!;
        string payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            Checkpoint = checkpointHex,
            Host = olderCode,
            Guests = new[] { newerCode, olderCode }
        });
        string sealedBlob;
        using (var envelope = (IDisposable)envelopeType.GetMethod("Create", s)!.Invoke(null, [vaultPassphrase])!)
        {
            sealedBlob = (string)envelopeType.GetMethod("Seal", fields)!.Invoke(envelope, [payload])!;
        }
        Check(!sealedBlob.Contains(olderCode, StringComparison.Ordinal)
            && !sealedBlob.Contains(newerCode, StringComparison.Ordinal)
            && !sealedBlob.Contains(checkpointHex, StringComparison.Ordinal),
            "sealed room vault ciphertext never exposes plaintext room codes or checkpoint");

        string vaultFile = Path.Combine(directory, "remembered-rooms-managed-vault-v1.txt");
        File.WriteAllText(vaultFile, sealedBlob);
        var startChild = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (string a in new[] { Assembly.GetExecutingAssembly().Location, paths[0], paths[1], "--read-rooms", directory })
            startChild.ArgumentList.Add(a);
        using var child = Process.Start(startChild)!;
        if (!child.WaitForExit(15_000)) { child.Kill(true); throw new InvalidOperationException("Restart fixture timed out"); }
        Check(child.ExitCode == 0, "a completely fresh process unlocks and restores hosted and multiple guest room credentials");

        bool wrongKeyRejected = false;
        try { envelopeType.GetMethod("Unlock", s)!.Invoke(null, [sealedBlob, "wrong-vault-passphrase-020"]); }
        catch (TargetInvocationException ex) when (ex.InnerException is System.Security.Cryptography.CryptographicException)
        { wrongKeyRejected = true; }
        Check(wrongKeyRejected, "wrong passphrase fails authenticated vault decryption");

        bool corruptVaultRejected = false;
        try { envelopeType.GetMethod("Unlock", s)!.Invoke(null, ["broken", vaultPassphrase]); }
        catch (TargetInvocationException ex) when (ex.InnerException is FormatException or InvalidDataException)
        { corruptVaultRejected = true; }
        Check(corruptVaultRejected, "corrupted vault payload is rejected");

        bool corruptStateRejected = false;
        try { storeType.GetMethod("ParseState", s)!.Invoke(null, ["broken"]); }
        catch (TargetInvocationException ex) when (ex.InnerException is System.Text.Json.JsonException or IOException)
        { corruptStateRejected = true; }
        Check(corruptStateRejected, "corrupted decrypted room state JSON is rejected");
    }
    finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    void Seed(string map, string reverse, string bits, string value)
    {
        ((Dictionary<string, int>)cache.GetField(map, s)!.GetValue(null)!).Add(value, 1);
        ((List<string>)cache.GetField(reverse, s)!.GetValue(null)!).Add(value);
        cache.GetProperty(bits, s)!.SetValue(null, 2);
    }
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}

static void VerifyColdProcess(Assembly mod, string directory)
{
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const string vaultPassphrase = "fixture-vault-passphrase-020";
    var storeType = mod.GetType("Sts2LanConnect.Scripts.EasyTierRoomStore", true)!;
    var envelopeType = mod.GetType("Sts2LanConnect.Scripts.RoomCodeEnvelope", true)!;
    var remembered = mod.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms", true)!;
    string blob = File.ReadAllText(Path.Combine(directory, "remembered-rooms-managed-vault-v1.txt"));
    object unlocked = envelopeType.GetMethod("Unlock", flags)!.Invoke(null, [blob, vaultPassphrase])!;
    var vault = (IDisposable)unlocked.GetType().GetField("Item1")!.GetValue(unlocked)!;
    string text;
    using (vault) text = (string)unlocked.GetType().GetField("Item2")!.GetValue(unlocked)!;
    object state = storeType.GetMethod("ParseState", flags)!.Invoke(null, [text])!;
    remembered.GetProperty("Current", flags)!.SetValue(null, state);
    var host = state.GetType().GetProperty("Host")!.GetValue(state);
    var guests = (Array)state.GetType().GetProperty("Guests")!.GetValue(state)!;
    var checkpoint = (string?)state.GetType().GetProperty("Checkpoint")!.GetValue(state);
    var resume = mod.GetType("Sts2LanConnect.Scripts.EasyTierResumeLobby", true)!;
    var join = mod.GetType("Sts2LanConnect.Scripts.JoinFriendScreenPatches", true)!;
    var resumeTag = resume.GetMethod("Marker", flags)!.Invoke(null, [host]);
    var match = join.GetMethod("FindRememberedRoom", flags)!.Invoke(null, [resumeTag]);
    if (checkpoint != new string('a', 64) || host is null || guests.Length != 2
        || !Equals(guests.GetValue(1), host) || Equals(guests.GetValue(0), host)
        || !Equals(match, host)) throw new InvalidOperationException("Cold room lookup failed");
}
