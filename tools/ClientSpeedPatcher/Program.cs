using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

const string DefaultDllPath = @"F:\Atlas Rogues\Games\AtlasRogues\Live\Win64\AtlasRogues_Data\Managed\Assembly-CSharp.dll";
const string DefaultVersion = "1.0.0";
const string DefaultCoOpUrl = "http://rouges.evos.live/join/";

bool dryRun = false;
bool restore = false;
string targetVersion = DefaultVersion;
string coopUrl = DefaultCoOpUrl;
string? dllPathArg = null;

for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
    {
        dryRun = true;
    }
    else if (arg.Equals("--restore", StringComparison.OrdinalIgnoreCase))
    {
        restore = true;
    }
    else if (arg.Equals("--version", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        targetVersion = args[++i];
    }
    else if (arg.StartsWith("--version=", StringComparison.OrdinalIgnoreCase))
    {
        targetVersion = arg["--version=".Length..];
    }
    else if (arg.Equals("--coop-url", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        coopUrl = args[++i];
    }
    else if (arg.StartsWith("--coop-url=", StringComparison.OrdinalIgnoreCase))
    {
        coopUrl = arg["--coop-url=".Length..];
    }
    else if (!arg.StartsWith('-') && dllPathArg is null)
    {
        dllPathArg = arg;
    }
}

if (!coopUrl.EndsWith('/'))
{
    coopUrl += "/";
}

string dllPath = dllPathArg ?? DefaultDllPath;

if (!File.Exists(dllPath))
{
    Console.WriteLine($"[ERROR] Assembly-CSharp.dll not found at: {dllPath}");
    Console.WriteLine("Usage: ClientSpeedPatcher [path-to-Assembly-CSharp.dll] [--version 1.0.0] [--coop-url http://rouges.evos.live/join/] [--dry-run] [--restore]");
    return 1;
}

string backupPath = dllPath + ".orig.bak";
if (restore)
{
    if (!File.Exists(backupPath))
    {
        Console.WriteLine($"[ERROR] Backup not found: {backupPath}");
        return 1;
    }
    File.Copy(backupPath, dllPath, overwrite: true);
    Console.WriteLine($"[OK] Restored original Assembly-CSharp.dll from {backupPath}");
    return 0;
}

Console.WriteLine($"=== Atlas Rogues Client Speed Patcher ===");
Console.WriteLine($"Target: {dllPath}");
if (dryRun) Console.WriteLine("Mode: DRY-RUN (no files will be modified)");

string managedDir = Path.GetDirectoryName(dllPath)!;
var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(managedDir);

int appliedCount = 0;
int alreadyPatchedCount = 0;

string tempOutPath = dllPath + ".patched.tmp";

using (var asm = AssemblyDefinition.ReadAssembly(dllPath, new ReaderParameters
{
    AssemblyResolver = resolver,
    ReadWrite = false
}))
{
    // Patch 1: Skip 10s UPnP discovery + synchronous ipinfo.io call in LobbyGameClientInterface.AssignGameClient
    PatchResult p1 = PatchSkipLoginUpnp(asm);
    Report("1. Skip 10s UPnP + ipinfo.io at login (LobbyGameClientInterface.AssignGameClient)", p1, ref appliedCount, ref alreadyPatchedCount);

    // Patch 2: Reduce Directory -> Lobby hardcoded 5.0s reconnect delay to 0.1s
    PatchResult p2 = PatchReconnectDelay(asm, "LobbyGameClientInterface", oldSeconds: 5.0, newSeconds: 0.1);
    Report("2. Directory -> Lobby delay 5.0s -> 0.1s (LobbyGameClientInterface.Update)", p2, ref appliedCount, ref alreadyPatchedCount);

    // Patch 3: Reduce MonitorGameServerInterface reconnect delay 1.0s -> 0.1s
    PatchResult p3 = PatchReconnectDelay(asm, "MonitorGameServerInterface", oldSeconds: 1.0, newSeconds: 0.1);
    Report("3. MonitorServer connect delay 1.0s -> 0.1s (MonitorGameServerInterface.Update)", p3, ref appliedCount, ref alreadyPatchedCount);

    // Patch 4: Raise Unity backgroundLoadingPriority from ThreadPriority.Low (0) to ThreadPriority.High (4) during frontend load
    PatchResult p4 = PatchBackgroundLoadingPriority(asm);
    Report("4. Frontend backgroundLoadingPriority Low -> High (AppState_FrontendLoadingScreen + UISplash)", p4, ref appliedCount, ref alreadyPatchedCount);

    // Patch 5: Override BuildVersion strings (STABLE-1-33-A-297596 / STABLE-1-33 / STABLE-1) to targetVersion
    PatchResult p5 = PatchBuildVersion(asm, targetVersion);
    Report($"5. BuildVersion Full/Short/MiniVersionString -> '{targetVersion}' (BuildVersion)", p5, ref appliedCount, ref alreadyPatchedCount);

    // Patch 6: Skip Co-Op hosting 10s UPnP discovery, Windows Firewall UAC prompt, and dead Gamigo Double-NAT dialog
    PatchResult p6 = PatchSkipCoOpUpnpAndFirewall(asm);
    Report("6. Skip Co-Op hosting UPnP + Firewall UAC + Gamigo Double-NAT popup (CoOpSessionManager)", p6, ref appliedCount, ref alreadyPatchedCount);

    // Patch 7: Update Co-Op invite link copy URL (remove leading space + dead domain) and accept any /join/GUID or bare GUID
    PatchResult p7 = PatchCoOpInviteLinks(asm, coopUrl);
    Report($"7. Co-Op invite URL -> '{coopUrl}' + accept any URL or bare code (CoOp.Link + UIAllstarsCharacterScreen)", p7, ref appliedCount, ref alreadyPatchedCount);

    // Patch 8: Fix Co-Op guest disconnect handler leak (5x RegisterHandler -> UnregisterHandler)
    PatchResult p8 = PatchCoOpDisconnectHandlerLeak(asm);
    Report("8. Fix Co-Op disconnect handler leak (5x RegisterHandler -> UnregisterHandler)", p8, ref appliedCount, ref alreadyPatchedCount);

    // Patch 9: Fix first-time hosted Co-Op run being hijacked into solo map by forced intro trailer
    PatchResult p9 = PatchCoOpFirstRunTrailerBug(asm);
    Report("9. Skip forced intro trailer when hosting Co-Op (UIAllstarsTitleScreen.StartNewRun)", p9, ref appliedCount, ref alreadyPatchedCount);

    // Patch 10: Disable dead Trion crash/exception uploader (http://debug.triongames.com/) and upload dialogs
    PatchResult p10 = PatchDisableTrionCrashUploader(asm);
    Report("10. Disable dead Trion crash/exception uploader (CrashReportSender + Detectors)", p10, ref appliedCount, ref alreadyPatchedCount);

    // Patch 11: Disable dead Early Access Feedback / delisted Steam Review nag popup
    PatchResult p11 = PatchDisableFeedbackReviewPopup(asm);
    Report("11. Disable dead Early Access Feedback/Steam Review popup (UIAllstarsTitleScreen.SetVisible)", p11, ref appliedCount, ref alreadyPatchedCount);

    // Patch 12: Faster splash loading (frame 1 instead of frame 5) and instant key-skip on TitleSplash
    PatchResult p12 = PatchFastSplash(asm);
    Report("12. Faster splash load + instant TitleSplash skip (UISplash + TitleSplash)", p12, ref appliedCount, ref alreadyPatchedCount);

    // Patch 13: Show real server login error message (e.g. "Account is already logged in.") instead of "Failed to connect to lobby server: Failed to connect to lobby server"
    PatchResult p13 = PatchShowRealLoginError(asm);
    Report("13. Show real server login error in-game (LobbyGameClientInterface + AppState_FrontendLoadingScreen)", p13, ref appliedCount, ref alreadyPatchedCount);

    // Patch 14: Fix Co-Op mid-run reconnect without relaunching the game
    PatchResult p14 = PatchCoOpReconnect(asm);
    Report("14. Fix Co-Op mid-run reconnect without relaunching (CoOpSessionManager + UIAllstarsCharacterScreen)", p14, ref appliedCount, ref alreadyPatchedCount);

    // Patch 15: Fix Co-Op guests failing to load with host (OnLeave event leak + pull guests out of Gear/Talents screen on match start)
    PatchResult p15 = PatchCoOpCombatLaunchSync(asm);
    Report("15. Fix Co-Op combat launch sync & OnLeave event leak (AppState_AllstarsMap + CoOpSessionManager)", p15, ref appliedCount, ref alreadyPatchedCount);

    // Patch 16: Fix empty-map softlock before Doomsday (recycle exhausted POI blacklist + auto-recover empty saves on load)
    PatchResult p16 = PatchEmptyMapSoftlock(asm);
    Report("16. Fix empty-map softlock before Doomsday (PointOfInterestManager.UpdateNodes + Deserialize)", p16, ref appliedCount, ref alreadyPatchedCount);

    // Patch 17: Restore Mission Accept button popup when clicking a POI on the Overworld Map instead of auto-launching immediately
    PatchResult p17 = PatchMissionAcceptButton(asm);
    Report("17. Restore Mission Accept button on POI click (UIAllstarsMapScreen.ConfigurePOI + StartButtonClicked)", p17, ref appliedCount, ref alreadyPatchedCount);

    PatchResult[] allResults = [p1, p2, p3, p4, p5, p6, p7, p8, p9, p10, p11, p12, p13, p14, p15, p16, p17];
    if (allResults.Any(r => r == PatchResult.Failed))
    {
        Console.WriteLine("\n[ABORT] One or more patches failed to match expected IL. DLL was NOT modified.");
        return 1;
    }

    if (!dryRun && appliedCount > 0)
    {
        if (!File.Exists(backupPath))
        {
            File.Copy(dllPath, backupPath, overwrite: false);
            Console.WriteLine($"\n[BACKUP] Saved original DLL to: {backupPath}");
        }

        asm.Write(tempOutPath);
    }
}

if (!dryRun && appliedCount > 0)
{
    File.Move(tempOutPath, dllPath, overwrite: true);
    Console.WriteLine($"[DONE] Applied {appliedCount} patch(es) ({alreadyPatchedCount} already applied). Patched DLL written to:\n       {dllPath}");
}
else if (dryRun)
{
    Console.WriteLine($"\n[DRY-RUN OK] Would apply {appliedCount} patch(es) ({alreadyPatchedCount} already applied).");
}
else
{
    Console.WriteLine($"\n[OK] DLL is already fully patched ({alreadyPatchedCount} patches present).");
}

return 0;

static void Report(string label, PatchResult result, ref int applied, ref int already)
{
    string tag = result switch
    {
        PatchResult.Applied => "[PATCHED]",
        PatchResult.AlreadyPatched => "[ALREADY]",
        _ => "[FAILED] "
    };
    Console.WriteLine($"  {tag} {label}");
    if (result == PatchResult.Applied) applied++;
    else if (result == PatchResult.AlreadyPatched) already++;
}

static PatchResult PatchSkipLoginUpnp(AssemblyDefinition asm)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "LobbyGameClientInterface");
    TypeDefinition? sm = type?.NestedTypes.FirstOrDefault(n => n.Name.Contains("<AssignGameClient>"));
    MethodDefinition? moveNext = sm?.Methods.FirstOrDefault(m => m.Name == "MoveNext");
    if (moveNext is null || !moveNext.HasBody) return PatchResult.Failed;

    var ins = moveNext.Body.Instructions;

    // Locate the "Starting connection to DirectoryServer {0}:{1}" log string that immediately follows the if (directoryServerAddress != null) UPnP block.
    int startConnIdx = -1;
    for (int i = 0; i < ins.Count; i++)
    {
        if (ins[i].OpCode == OpCodes.Ldstr && ins[i].Operand is string s && s.StartsWith("Starting connection to DirectoryServer", StringComparison.Ordinal))
        {
            startConnIdx = i;
            break;
        }
    }
    if (startConnIdx < 0) return PatchResult.Failed;

    // Locate the first NATUtils.GetNATDevice() call before startConnIdx.
    int natCallIdx = -1;
    for (int i = 0; i < startConnIdx; i++)
    {
        if (ins[i].OpCode == OpCodes.Call && ins[i].Operand is MethodReference mr && mr.DeclaringType.Name == "NATUtils" && mr.Name == "GetNATDevice")
        {
            natCallIdx = i;
            break;
        }
    }
    if (natCallIdx < 0) return PatchResult.Failed;

    // Walk backwards from natCallIdx to find:
    //   ldarg.0
    //   ldfld directoryServerAddress
    //   brfalse <target>  (where <target> is near startConnIdx, right after the UPnP + ipinfo.io block)
    for (int i = natCallIdx - 1; i >= 2; i--)
    {
        Instruction cur = ins[i];
        if ((cur.OpCode == OpCodes.Brfalse || cur.OpCode == OpCodes.Brfalse_S)
            && cur.Operand is Instruction target
            && ins[i - 1].OpCode == OpCodes.Ldfld
            && ins[i - 1].Operand is FieldReference fr && fr.Name == "directoryServerAddress"
            && ins[i - 2].OpCode == OpCodes.Ldarg_0)
        {
            int targetIdx = ins.IndexOf(target);
            if (targetIdx > natCallIdx && targetIdx <= startConnIdx)
            {
                // Replace ldarg.0; ldfld directoryServerAddress; brfalse <target> with nop; nop; br <target>
                moveNext.Body.SimplifyMacros();
                ins[i - 2].OpCode = OpCodes.Nop;
                ins[i - 2].Operand = null;
                ins[i - 1].OpCode = OpCodes.Nop;
                ins[i - 1].Operand = null;
                cur.OpCode = OpCodes.Br;
                cur.Operand = target;
                moveNext.Body.OptimizeMacros();
                return PatchResult.Applied;
            }
        }

        // Idempotency check: already replaced with nop; nop; br <target>
        if ((cur.OpCode == OpCodes.Br || cur.OpCode == OpCodes.Br_S)
            && cur.Operand is Instruction brTarget
            && ins[i - 1].OpCode == OpCodes.Nop
            && ins[i - 2].OpCode == OpCodes.Nop)
        {
            int targetIdx = ins.IndexOf(brTarget);
            if (targetIdx > natCallIdx && targetIdx <= startConnIdx)
            {
                return PatchResult.AlreadyPatched;
            }
        }
    }

    return PatchResult.Failed;
}

static PatchResult PatchReconnectDelay(AssemblyDefinition asm, string typeName, double oldSeconds, double newSeconds)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == typeName);
    MethodDefinition? update = type?.Methods.FirstOrDefault(m => m.Name == "Update");
    if (update is null || !update.HasBody) return PatchResult.Failed;

    var ins = update.Body.Instructions;
    for (int i = 2; i < ins.Count - 1; i++)
    {
        if (ins[i].OpCode == OpCodes.Ldc_R8
            && ins[i].Operand is double val
            && ins[i + 1].OpCode == OpCodes.Call
            && ins[i + 1].Operand is MethodReference mr
            && mr.DeclaringType.FullName == "System.TimeSpan"
            && mr.Name == "FromSeconds"
            && ins[i - 2].Operand is FieldReference fr
            && fr.Name == "m_reconnectDelayTimer")
        {
            if (Math.Abs(val - newSeconds) < 0.0001)
            {
                return PatchResult.AlreadyPatched;
            }
            if (Math.Abs(val - oldSeconds) < 0.0001)
            {
                ins[i].Operand = newSeconds;
                return PatchResult.Applied;
            }
        }
    }

    return PatchResult.Failed;
}

static PatchResult PatchBackgroundLoadingPriority(AssemblyDefinition asm)
{
    var methods = new List<MethodDefinition>();
    TypeDefinition? feType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "AppState_FrontendLoadingScreen");
    if (feType is not null)
    {
        foreach (string smName in new[] { "<WaitForLoadUIBackground>", "<LoadUIAndFrontEndBackground>", "<LoadFrontEndBackground>" })
        {
            MethodDefinition? mn = feType.NestedTypes
                .FirstOrDefault(n => n.Name.Contains(smName))
                ?.Methods.FirstOrDefault(m => m.Name == "MoveNext");
            if (mn is not null && mn.HasBody) methods.Add(mn);
        }
    }

    TypeDefinition? splashType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UISplash");
    if (splashType is not null)
    {
        foreach (MethodDefinition m in splashType.Methods.Where(m => m.HasBody))
        {
            methods.Add(m);
        }
    }

    int patched = 0;
    int already = 0;

    foreach (MethodDefinition m in methods)
    {
        var ins = m.Body.Instructions;
        for (int i = 1; i < ins.Count; i++)
        {
            if (ins[i].OpCode == OpCodes.Call
                && ins[i].Operand is MethodReference mr
                && mr.DeclaringType.FullName == "UnityEngine.Application"
                && mr.Name == "set_backgroundLoadingPriority")
            {
                Instruction prev = ins[i - 1];
                if (prev.OpCode == OpCodes.Ldc_I4_0) // ThreadPriority.Low
                {
                    prev.OpCode = OpCodes.Ldc_I4_4;  // ThreadPriority.High
                    patched++;
                }
                else if (prev.OpCode == OpCodes.Ldc_I4_4)
                {
                    already++;
                }
            }
        }
    }

    if (patched > 0) return PatchResult.Applied;
    if (already >= 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchBuildVersion(AssemblyDefinition asm, string targetVersion)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "BuildVersion");
    if (type is null) return PatchResult.Failed;

    string[] getterNames = ["get_FullVersionString", "get_ShortVersionString", "get_MiniVersionString"];
    int patched = 0;
    int already = 0;

    foreach (string getterName in getterNames)
    {
        MethodDefinition? method = type.Methods.FirstOrDefault(m => m.Name == getterName && m.Parameters.Count == 0);
        if (method is null || !method.HasBody) return PatchResult.Failed;

        var ins = method.Body.Instructions;
        if (ins.Count == 2
            && ins[0].OpCode == OpCodes.Ldstr
            && string.Equals(ins[0].Operand as string, targetVersion, StringComparison.Ordinal)
            && ins[1].OpCode == OpCodes.Ret)
        {
            already++;
            continue;
        }

        method.Body.ExceptionHandlers.Clear();
        method.Body.Variables.Clear();
        method.Body.InitLocals = false;
        ins.Clear();

        ILProcessor il = method.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldstr, targetVersion));
        il.Append(il.Create(OpCodes.Ret));
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == getterNames.Length) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchSkipCoOpUpnpAndFirewall(AssemblyDefinition asm)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.CoOpSessionManager");
    MethodDefinition? method = type?.Methods.FirstOrDefault(m => m.Name == "CheckAndConfigureExternalCommunications");
    if (method is null || !method.HasBody) return PatchResult.Failed;

    var ins = method.Body.Instructions;
    if (ins.Count == 2
        && ins[0].OpCode == OpCodes.Call
        && ins[0].Operand is MethodReference mr
        && mr.Name == "get_CompletedTask"
        && ins[1].OpCode == OpCodes.Ret)
    {
        return PatchResult.AlreadyPatched;
    }

    TypeDefinition? taskType = method.ReturnType.Resolve();
    MethodDefinition? completedTaskGetter = taskType?.Methods.FirstOrDefault(m => m.Name == "get_CompletedTask" && m.Parameters.Count == 0);
    if (completedTaskGetter is null) return PatchResult.Failed;

    MethodReference importedGetter = asm.MainModule.ImportReference(completedTaskGetter);

    method.Body.ExceptionHandlers.Clear();
    method.Body.Variables.Clear();
    method.Body.InitLocals = false;
    ins.Clear();

    ILProcessor il = method.Body.GetILProcessor();
    il.Append(il.Create(OpCodes.Call, importedGetter));
    il.Append(il.Create(OpCodes.Ret));
    return PatchResult.Applied;
}

static PatchResult PatchCoOpInviteLinks(AssemblyDefinition asm, string coopUrl)
{
    const string FlexibleJoinRegex = @"(?:https?://[^\s/]+/join/)?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})";
    string expectedHintText = $"Format is invalid, use <color=#FFEEAA>{coopUrl}CODE</color> or paste CODE";

    int patched = 0;
    int already = 0;

    // 1. CoOp.Link.ValidateWeblink: update Regex.Match pattern to accept any /join/<guid> URL or a bare GUID
    TypeDefinition? linkType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.Link");
    MethodDefinition? validate = linkType?.Methods.FirstOrDefault(m => m.Name == "ValidateWeblink");
    if (validate is null || !validate.HasBody) return PatchResult.Failed;

    bool foundRegex = false;
    var vIns = validate.Body.Instructions;
    for (int i = 1; i < vIns.Count; i++)
    {
        if (vIns[i].OpCode == OpCodes.Call
            && vIns[i].Operand is MethodReference mr
            && mr.DeclaringType.FullName == "System.Text.RegularExpressions.Regex"
            && mr.Name == "Match"
            && vIns[i - 1].OpCode == OpCodes.Ldstr
            && vIns[i - 1].Operand is string pattern)
        {
            foundRegex = true;
            if (pattern == FlexibleJoinRegex)
            {
                already++;
            }
            else
            {
                vIns[i - 1].Operand = FlexibleJoinRegex;
                patched++;
            }
            break;
        }
    }
    if (!foundRegex) return PatchResult.Failed;

    // 2. UIAllstarsCharacterScreen.OnCopyMultiplayerSessionLinkToSystemClipboardButtonClicked: replace " https://atlasrogues.com/join/" with coopUrl
    TypeDefinition? charScreen = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsCharacterScreen");
    MethodDefinition? copyBtn = charScreen?.Methods.FirstOrDefault(m => m.Name == "OnCopyMultiplayerSessionLinkToSystemClipboardButtonClicked");
    if (copyBtn is null || !copyBtn.HasBody) return PatchResult.Failed;

    bool foundCopyStr = false;
    var cIns = copyBtn.Body.Instructions;
    for (int i = 0; i < cIns.Count - 2; i++)
    {
        if (cIns[i].OpCode == OpCodes.Ldstr
            && cIns[i].Operand is string copyPrefix
            && cIns[i + 1].OpCode == OpCodes.Ldarg_0
            && cIns[i + 2].OpCode == OpCodes.Ldfld
            && cIns[i + 2].Operand is FieldReference fr
            && fr.Name == "CoOpSessionId")
        {
            foundCopyStr = true;
            if (copyPrefix == coopUrl)
            {
                already++;
            }
            else
            {
                cIns[i].Operand = coopUrl;
                patched++;
            }
            break;
        }
    }
    if (!foundCopyStr) return PatchResult.Failed;

    // 3. UIAllstarsCharacterScreen.OnJoinCoOpSessionInputFieldChanged: update validation hint text
    MethodDefinition? inputChanged = charScreen?.Methods.FirstOrDefault(m => m.Name == "OnJoinCoOpSessionInputFieldChanged");
    if (inputChanged is null || !inputChanged.HasBody) return PatchResult.Failed;

    bool foundHint = false;
    var hIns = inputChanged.Body.Instructions;
    for (int i = 0; i < hIns.Count; i++)
    {
        if (hIns[i].OpCode == OpCodes.Ldstr
            && hIns[i].Operand is string hint
            && hint.StartsWith("Format is invalid, use ", StringComparison.Ordinal))
        {
            foundHint = true;
            if (hint == expectedHintText)
            {
                already++;
            }
            else
            {
                hIns[i].Operand = expectedHintText;
                patched++;
            }
            break;
        }
    }
    if (!foundHint) return PatchResult.Failed;

    // 4. UIAllstarsCharacterScreen.Awake: override the serialized TMP_InputField placeholder text from uiscenes.bundle
    //    ("https://atlasrogues.com/join/5C27C4A1-3439-4284-8269-64AEB6583E7B") at runtime without modifying Unity bundles
    string expectedPlaceholder = $"{coopUrl}5C27C4A1-3439-4284-8269-64AEB6583E7B";
    MethodDefinition? awake = charScreen?.Methods.FirstOrDefault(m => m.Name == "Awake" && m.Parameters.Count == 0);
    FieldDefinition? linkInputField = charScreen?.Fields.FirstOrDefault(f => f.Name == "joinExistingCoOpSessionLinkInput");
    FieldDefinition? valTextField = charScreen?.Fields.FirstOrDefault(f => f.Name == "joinExistingCoOpSessionValidationText");
    if (awake is null || !awake.HasBody || linkInputField is null || valTextField is null) return PatchResult.Failed;

    var aIns = awake.Body.Instructions;
    bool foundPlaceholderPatch = false;
    for (int i = 1; i < aIns.Count; i++)
    {
        if (aIns[i].OpCode == OpCodes.Callvirt
            && aIns[i].Operand is MethodReference mr
            && mr.DeclaringType.FullName == "TMPro.TMP_Text"
            && mr.Name == "set_text"
            && aIns[i - 1].OpCode == OpCodes.Ldstr
            && aIns[i - 1].Operand is string existingPlaceholder)
        {
            foundPlaceholderPatch = true;
            if (existingPlaceholder == expectedPlaceholder)
            {
                already++;
            }
            else
            {
                aIns[i - 1].Operand = expectedPlaceholder;
                patched++;
            }
            break;
        }
    }

    if (!foundPlaceholderPatch)
    {
        TypeDefinition? inputType = linkInputField.FieldType.Resolve();
        MethodDefinition? getPlaceholderDef = inputType?.Methods.FirstOrDefault(m => m.Name == "get_placeholder" && m.Parameters.Count == 0);
        TypeDefinition? tmpTextDef = valTextField.FieldType.Resolve()?.BaseType?.Resolve();
        MethodDefinition? setTextDef = tmpTextDef?.Methods.FirstOrDefault(m => m.Name == "set_text" && m.Parameters.Count == 1);
        TypeDefinition? unityObjDef = inputType?.BaseType?.Resolve();
        while (unityObjDef is not null && unityObjDef.FullName != "UnityEngine.Object")
        {
            unityObjDef = unityObjDef.BaseType?.Resolve();
        }
        MethodDefinition? opInequalityDef = unityObjDef?.Methods.FirstOrDefault(m => m.Name == "op_Inequality" && m.Parameters.Count == 2);

        if (getPlaceholderDef is null || tmpTextDef is null || setTextDef is null || opInequalityDef is null)
        {
            return PatchResult.Failed;
        }

        MethodReference getPlaceholderRef = asm.MainModule.ImportReference(getPlaceholderDef);
        TypeReference tmpTextRef = asm.MainModule.ImportReference(tmpTextDef);
        MethodReference setTextRef = asm.MainModule.ImportReference(setTextDef);
        MethodReference opInequalityRef = asm.MainModule.ImportReference(opInequalityDef);

        Instruction finalRet = aIns[^1];
        if (finalRet.OpCode != OpCodes.Ret) return PatchResult.Failed;

        awake.Body.SimplifyMacros();
        ILProcessor il = awake.Body.GetILProcessor();
        Instruction popInstr = il.Create(OpCodes.Pop);

        il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldfld, linkInputField));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldnull));
        il.InsertBefore(finalRet, il.Create(OpCodes.Call, opInequalityRef));
        il.InsertBefore(finalRet, il.Create(OpCodes.Brfalse, finalRet));

        il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldfld, linkInputField));
        il.InsertBefore(finalRet, il.Create(OpCodes.Callvirt, getPlaceholderRef));
        il.InsertBefore(finalRet, il.Create(OpCodes.Isinst, tmpTextRef));
        il.InsertBefore(finalRet, il.Create(OpCodes.Dup));
        il.InsertBefore(finalRet, il.Create(OpCodes.Brfalse, popInstr));

        il.InsertBefore(finalRet, il.Create(OpCodes.Ldstr, expectedPlaceholder));
        il.InsertBefore(finalRet, il.Create(OpCodes.Callvirt, setTextRef));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ret));
        il.InsertBefore(finalRet, popInstr);

        awake.Body.OptimizeMacros();
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 4) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchCoOpDisconnectHandlerLeak(AssemblyDefinition asm)
{
    TypeDefinition? mgrType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.CoOpSessionManager");
    MethodDefinition? method = mgrType?.Methods.FirstOrDefault(m => m.Name == "HandleLocalClientDisconnectedFromServer");
    TypeDefinition? extType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.InsightClientExtensions");
    MethodDefinition? unregisterDef = extType?.Methods.FirstOrDefault(m =>
        m.Name == "UnregisterHandler"
        && m.GenericParameters.Count == 1
        && m.Parameters.Count == 2);

    if (method is null || !method.HasBody || unregisterDef is null) return PatchResult.Failed;

    int fixedCount = 0;
    int unregisterCount = 0;

    foreach (Instruction ins in method.Body.Instructions)
    {
        if (ins.OpCode == OpCodes.Call && ins.Operand is GenericInstanceMethod gim
            && gim.ElementMethod.DeclaringType.FullName == "CoOp.InsightClientExtensions")
        {
            if (gim.ElementMethod.Name == "RegisterHandler" && gim.GenericArguments.Count == 1)
            {
                var replacement = new GenericInstanceMethod(unregisterDef);
                replacement.GenericArguments.Add(gim.GenericArguments[0]);
                ins.Operand = replacement;
                fixedCount++;
            }
            else if (gim.ElementMethod.Name == "UnregisterHandler")
            {
                unregisterCount++;
            }
        }
    }

    if (fixedCount > 0) return PatchResult.Applied;
    if (unregisterCount >= 30) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchCoOpFirstRunTrailerBug(AssemblyDefinition asm)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsTitleScreen");
    MethodDefinition? method = type?.Methods.FirstOrDefault(m => m.Name == "StartNewRun" && m.Parameters.Count == 1);
    if (method is null || !method.HasBody) return PatchResult.Failed;

    var ins = method.Body.Instructions;
    int watchedIdx = -1;
    for (int i = 0; i < ins.Count; i++)
    {
        if (ins[i].OpCode == OpCodes.Ldstr && ins[i].Operand is string s && s == "WatchedTrailer")
        {
            watchedIdx = i;
            break;
        }
    }
    if (watchedIdx < 0) return PatchResult.Failed;

    // Find the brtrue after PlayerPrefs.GetInt("WatchedTrailer" + accountId, 0) that jumps to AppState_AllstarsCharacter.Get()
    Instruction? skipTarget = null;
    for (int i = watchedIdx + 1; i < Math.Min(watchedIdx + 10, ins.Count); i++)
    {
        if ((ins[i].OpCode == OpCodes.Brtrue || ins[i].OpCode == OpCodes.Brtrue_S)
            && ins[i].Operand is Instruction target
            && target.OpCode == OpCodes.Call
            && target.Operand is MethodReference mr
            && mr.DeclaringType.FullName == "AppState_AllstarsCharacter"
            && mr.Name == "Get")
        {
            skipTarget = target;
            break;
        }
    }
    if (skipTarget is null) return PatchResult.Failed;

    // Idempotency check: ldarg.1; brtrue <skipTarget> directly precedes ldstr "WatchedTrailer"
    if (watchedIdx >= 2
        && ins[watchedIdx - 2].OpCode == OpCodes.Ldarg_1
        && (ins[watchedIdx - 1].OpCode == OpCodes.Brtrue || ins[watchedIdx - 1].OpCode == OpCodes.Brtrue_S)
        && ReferenceEquals(ins[watchedIdx - 1].Operand, skipTarget))
    {
        return PatchResult.AlreadyPatched;
    }

    method.Body.SimplifyMacros();
    ILProcessor il = method.Body.GetILProcessor();
    Instruction anchor = ins[watchedIdx];
    il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_1));
    il.InsertBefore(anchor, il.Create(OpCodes.Brtrue, skipTarget));
    method.Body.OptimizeMacros();
    return PatchResult.Applied;
}

static PatchResult PatchDisableTrionCrashUploader(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    // 1. CrashReportSender.Send(string) -> return false;
    MethodDefinition? sendMethod = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "CrashReportSender")
        ?.Methods.FirstOrDefault(m => m.Name == "Send" && m.Parameters.Count == 1);
    if (sendMethod is null || !sendMethod.HasBody) return PatchResult.Failed;
    PatchBoolReturnFalse(sendMethod, ref patched, ref already);

    // 2. ClientCrashReportDetector.CreateFirstDialog() -> return;
    MethodDefinition? createDialog = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "ClientCrashReportDetector")
        ?.Methods.FirstOrDefault(m => m.Name == "CreateFirstDialog" && m.Parameters.Count == 0);
    if (createDialog is null || !createDialog.HasBody) return PatchResult.Failed;
    if (createDialog.Body.Instructions.Count == 1 && createDialog.Body.Instructions[0].OpCode == OpCodes.Ret)
    {
        already++;
    }
    else
    {
        createDialog.Body.ExceptionHandlers.Clear();
        createDialog.Body.Variables.Clear();
        createDialog.Body.InitLocals = false;
        createDialog.Body.Instructions.Clear();
        createDialog.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
        patched++;
    }

    // 3. ClientExceptionDetector.UploadExceptionReport(...) -> return false;
    MethodDefinition? uploadExc = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "ClientExceptionDetector")
        ?.Methods.FirstOrDefault(m => m.Name == "UploadExceptionReport");
    if (uploadExc is null || !uploadExc.HasBody) return PatchResult.Failed;
    PatchBoolReturnFalse(uploadExc, ref patched, ref already);

    if (patched > 0) return PatchResult.Applied;
    if (already == 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static void PatchBoolReturnFalse(MethodDefinition method, ref int patched, ref int already)
{
    var ins = method.Body.Instructions;
    if (ins.Count == 2 && ins[0].OpCode == OpCodes.Ldc_I4_0 && ins[1].OpCode == OpCodes.Ret)
    {
        already++;
        return;
    }

    method.Body.ExceptionHandlers.Clear();
    method.Body.Variables.Clear();
    method.Body.InitLocals = false;
    ins.Clear();

    ILProcessor il = method.Body.GetILProcessor();
    il.Append(il.Create(OpCodes.Ldc_I4_0));
    il.Append(il.Create(OpCodes.Ret));
    patched++;
}

static PatchResult PatchDisableFeedbackReviewPopup(AssemblyDefinition asm)
{
    TypeDefinition? type = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsTitleScreen");
    MethodDefinition? method = type?.Methods.FirstOrDefault(m => m.Name == "SetVisible" && m.Parameters.Count == 1);
    if (method is null || !method.HasBody) return PatchResult.Failed;

    var ins = method.Body.Instructions;
    for (int i = 0; i < ins.Count - 4; i++)
    {
        if (ins[i].OpCode == OpCodes.Ldfld
            && ins[i].Operand is FieldReference fr
            && fr.Name == "_feedbackDialogQueued"
            && (ins[i + 1].OpCode == OpCodes.Brfalse || ins[i + 1].OpCode == OpCodes.Brfalse_S))
        {
            if (ins[i + 2].OpCode == OpCodes.Call
                && ins[i + 2].Operand is MethodReference mr
                && mr.Name == "OpenFeedbackReviewDialog"
                && ins[i + 3].OpCode == OpCodes.Pop)
            {
                ins[i + 2].OpCode = OpCodes.Nop;
                ins[i + 2].Operand = null;
                ins[i + 3].OpCode = OpCodes.Nop;
                ins[i + 3].Operand = null;
                return PatchResult.Applied;
            }

            if (ins[i + 2].OpCode == OpCodes.Nop && ins[i + 3].OpCode == OpCodes.Nop)
            {
                return PatchResult.AlreadyPatched;
            }
        }
    }

    return PatchResult.Failed;
}

static PatchResult PatchFastSplash(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    // 1. UISplash.Update: start LoadSceneAsync on frame 1 instead of waiting 5 frames
    MethodDefinition? splashUpdate = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "UISplash")
        ?.Methods.FirstOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0);
    if (splashUpdate is null || !splashUpdate.HasBody) return PatchResult.Failed;

    bool foundFrameCheck = false;
    var uIns = splashUpdate.Body.Instructions;
    for (int i = 1; i < uIns.Count - 1; i++)
    {
        if (uIns[i - 1].OpCode == OpCodes.Ldfld
            && uIns[i - 1].Operand is FieldReference fr
            && fr.Name == "m_updateCount"
            && (uIns[i + 1].OpCode == OpCodes.Bne_Un || uIns[i + 1].OpCode == OpCodes.Bne_Un_S))
        {
            foundFrameCheck = true;
            if (uIns[i].OpCode == OpCodes.Ldc_I4_5)
            {
                uIns[i].OpCode = OpCodes.Ldc_I4_1;
                patched++;
            }
            else if (uIns[i].OpCode == OpCodes.Ldc_I4_1)
            {
                already++;
            }
            else
            {
                return PatchResult.Failed;
            }
            break;
        }
    }
    if (!foundFrameCheck) return PatchResult.Failed;

    // 2. TitleSplash.PlaySplashScreen: set allowExit = true immediately so any key/click skips the intro animation right away
    TypeDefinition? titleSplash = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "TitleSplash");
    MethodDefinition? playSplash = titleSplash?.Methods.FirstOrDefault(m => m.Name == "PlaySplashScreen" && m.Parameters.Count == 0);
    FieldDefinition? allowExitField = titleSplash?.Fields.FirstOrDefault(f => f.Name == "allowExit");
    if (playSplash is null || !playSplash.HasBody || allowExitField is null) return PatchResult.Failed;

    var pIns = playSplash.Body.Instructions;
    bool alreadySetsAllowExit = false;
    for (int i = 2; i < pIns.Count; i++)
    {
        if (pIns[i].OpCode == OpCodes.Stfld
            && pIns[i].Operand is FieldReference sfr
            && sfr.Name == "allowExit"
            && pIns[i - 1].OpCode == OpCodes.Ldc_I4_1
            && pIns[i - 2].OpCode == OpCodes.Ldarg_0)
        {
            alreadySetsAllowExit = true;
            break;
        }
    }

    if (alreadySetsAllowExit)
    {
        already++;
    }
    else
    {
        Instruction ret = pIns[^1];
        if (ret.OpCode != OpCodes.Ret) return PatchResult.Failed;
        ILProcessor il = playSplash.Body.GetILProcessor();
        il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(ret, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(ret, il.Create(OpCodes.Stfld, allowExitField));
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 2) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchShowRealLoginError(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    TypeDefinition? respBaseType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "AllianceResponseBase");
    FieldDefinition? errorMessageField = respBaseType?.Fields.FirstOrDefault(f => f.Name == "ErrorMessage");
    if (errorMessageField is null) return PatchResult.Failed;

    // 1. LobbyGameClientInterface/<>c__DisplayClass*::<OnConnected>b__1 (handleRequestFailure):
    //    Copy the server error `message` (ldarg.1) into `registerResponse.ErrorMessage` instead of discarding it!
    TypeDefinition? lgiType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "LobbyGameClientInterface");
    MethodDefinition? handleReqFailure = null;
    if (lgiType is not null)
    {
        foreach (TypeDefinition nt in lgiType.NestedTypes)
        {
            foreach (MethodDefinition m in nt.Methods.Where(m => m.HasBody && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"))
            {
                if (m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && i.Operand is string s && s == "FailedToConnectToLobbyServer"))
                {
                    handleReqFailure = m;
                    break;
                }
            }
            if (handleReqFailure is not null) break;
        }
    }
    if (handleReqFailure is null) return PatchResult.Failed;

    var hIns = handleReqFailure.Body.Instructions;
    bool alreadySetsErrMsg = hIns.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "ErrorMessage");
    if (alreadySetsErrMsg)
    {
        already++;
    }
    else
    {
        Instruction? stLocalized = hIns.FirstOrDefault(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "LocalizedFailure");
        FieldReference? regRespField = hIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "registerResponse")
            ?.Operand as FieldReference;
        if (stLocalized is null || regRespField is null) return PatchResult.Failed;

        ILProcessor il = handleReqFailure.Body.GetILProcessor();
        Instruction i1 = il.Create(OpCodes.Ldarg_0);
        Instruction i2 = il.Create(OpCodes.Ldfld, regRespField);
        Instruction i3 = il.Create(OpCodes.Ldarg_1);
        Instruction i4 = il.Create(OpCodes.Stfld, errorMessageField);
        il.InsertAfter(stLocalized, i1);
        il.InsertAfter(i1, i2);
        il.InsertAfter(i2, i3);
        il.InsertAfter(i3, i4);
        patched++;
    }

    // 2. AppState_FrontendLoadingScreen.HandleConnectedToLobbyServer(RegisterGameClientResponse):
    //    (a) Only overwrite response.ErrorMessage with LocalizedFailure.ToString() when response.ErrorMessage is null/empty.
    //    (b) Display response.ErrorMessage on the big mainErrorText banner instead of generic "Failed to connect to lobby server".
    TypeDefinition? flsType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "AppState_FrontendLoadingScreen");
    MethodDefinition? handleConn = flsType?.Methods.FirstOrDefault(m => m.Name == "HandleConnectedToLobbyServer" && m.Parameters.Count == 1);
    if (handleConn is null || !handleConn.HasBody) return PatchResult.Failed;

    var fIns = handleConn.Body.Instructions;

    // 2a: Guard `if (response.LocalizedFailure != null)` with `if (response.ErrorMessage.IsNullOrEmpty())`
    int locFailLoadIdx = -1;
    for (int i = 1; i < fIns.Count - 1; i++)
    {
        if (fIns[i - 1].OpCode == OpCodes.Ldarg_1
            && fIns[i].OpCode == OpCodes.Ldfld
            && fIns[i].Operand is FieldReference fr
            && fr.Name == "LocalizedFailure"
            && (fIns[i + 1].OpCode == OpCodes.Brfalse || fIns[i + 1].OpCode == OpCodes.Brfalse_S))
        {
            locFailLoadIdx = i - 1;
            break;
        }
    }
    if (locFailLoadIdx < 0) return PatchResult.Failed;

    Instruction? skipLocalizedTarget = fIns[locFailLoadIdx + 2].Operand as Instruction;
    if (skipLocalizedTarget is null) return PatchResult.Failed;

    bool alreadyGuarded = locFailLoadIdx >= 4
        && fIns[locFailLoadIdx - 4].OpCode == OpCodes.Ldarg_1
        && fIns[locFailLoadIdx - 3].OpCode == OpCodes.Ldfld
        && fIns[locFailLoadIdx - 3].Operand is FieldReference gfr && gfr.Name == "ErrorMessage"
        && fIns[locFailLoadIdx - 2].OpCode == OpCodes.Call
        && fIns[locFailLoadIdx - 2].Operand is MethodReference gmr && gmr.Name == "IsNullOrEmpty"
        && (fIns[locFailLoadIdx - 1].OpCode == OpCodes.Brfalse || fIns[locFailLoadIdx - 1].OpCode == OpCodes.Brfalse_S);

    if (alreadyGuarded)
    {
        already++;
    }
    else
    {
        MethodReference? isNullOrEmptyRef = fIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "IsNullOrEmpty")
            ?.Operand as MethodReference;
        if (isNullOrEmptyRef is null) return PatchResult.Failed;

        handleConn.Body.SimplifyMacros();
        ILProcessor il = handleConn.Body.GetILProcessor();
        Instruction anchor = fIns[locFailLoadIdx];
        il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, errorMessageField));
        il.InsertBefore(anchor, il.Create(OpCodes.Call, isNullOrEmptyRef));
        il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, skipLocalizedTarget));
        handleConn.Body.OptimizeMacros();
        patched++;
    }

    // 2b: Replace mainErrorText argument to StartError(mainErrorText, subErrorText) with response.ErrorMessage
    fIns = handleConn.Body.Instructions;
    int startErrorIdx = -1;
    for (int i = 0; i < fIns.Count; i++)
    {
        if (fIns[i].OpCode == OpCodes.Call && fIns[i].Operand is MethodReference mr && mr.Name == "StartError")
        {
            startErrorIdx = i;
            break;
        }
    }
    if (startErrorIdx < 4) return PatchResult.Failed;

    // Check if already replaced: ... ldarg.0; ldarg.1; ldfld ErrorMessage; nop; ldloc.0; call StartError
    if (startErrorIdx >= 5
        && fIns[startErrorIdx - 4].OpCode == OpCodes.Ldarg_1
        && fIns[startErrorIdx - 3].OpCode == OpCodes.Ldfld
        && fIns[startErrorIdx - 3].Operand is FieldReference efr && efr.Name == "ErrorMessage")
    {
        already++;
    }
    else if (startErrorIdx >= 5
        && fIns[startErrorIdx - 4].OpCode == OpCodes.Ldstr
        && fIns[startErrorIdx - 4].Operand is string sMain && sMain == "FailedToConnectToLobbyServer"
        && fIns[startErrorIdx - 3].OpCode == OpCodes.Ldstr
        && fIns[startErrorIdx - 2].OpCode == OpCodes.Call
        && fIns[startErrorIdx - 2].Operand is MethodReference trMr && trMr.Name == "TR")
    {
        // Replace: ldstr "FailedToConnectToLobbyServer"; ldstr "Frontend"; call StringUtil::TR
        // With:    ldarg.1; ldfld ErrorMessage; nop
        fIns[startErrorIdx - 4].OpCode = OpCodes.Ldarg_1;
        fIns[startErrorIdx - 4].Operand = null;
        fIns[startErrorIdx - 3].OpCode = OpCodes.Ldfld;
        fIns[startErrorIdx - 3].Operand = errorMessageField;
        fIns[startErrorIdx - 2].OpCode = OpCodes.Nop;
        fIns[startErrorIdx - 2].Operand = null;
        patched++;
    }
    else
    {
        return PatchResult.Failed;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchCoOpReconnect(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    TypeDefinition? mgrType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.CoOpSessionManager");
    if (mgrType is null) return PatchResult.Failed;

    // 14a. CoOpSessionManager.ShouldConnectingPlayerGoToMap:
    //      Replace legacy AppState_CharacterSelect.Get() with AppState_AllstarsCharacter.Get() so guests
    //      reconnecting while host is in Gear/Talents/Character screen still get UIStateGotoMapNotification.
    MethodDefinition? shouldGoMap = mgrType.Methods.FirstOrDefault(m => m.Name == "ShouldConnectingPlayerGoToMap" && m.Parameters.Count == 0);
    MethodDefinition? allstarsCharGet = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "AppState_AllstarsCharacter")
        ?.Methods.FirstOrDefault(m => m.Name == "Get" && m.Parameters.Count == 0);
    if (shouldGoMap is null || !shouldGoMap.HasBody || allstarsCharGet is null) return PatchResult.Failed;

    bool foundGoMapCall = false;
    foreach (Instruction ins in shouldGoMap.Body.Instructions)
    {
        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr && mr.Name == "Get")
        {
            if (mr.DeclaringType.FullName == "AppState_CharacterSelect")
            {
                ins.Operand = allstarsCharGet;
                patched++;
                foundGoMapCall = true;
                break;
            }
            if (mr.DeclaringType.FullName == "AppState_AllstarsCharacter")
            {
                already++;
                foundGoMapCall = true;
                break;
            }
        }
    }
    if (!foundGoMapCall) return PatchResult.Failed;

    // 14b. CoOpSessionManager.HandleJoinSessionRequest:
    //      When a returning player reconnects, remove their old value.ConnectionId from m_pendingDisconnects
    //      before replacing value.ConnectionPersistent = conn, so the 30s timeout doesn't leave a stale disconnect.
    MethodDefinition? handleJoin = mgrType.Methods.FirstOrDefault(m => m.Name == "HandleJoinSessionRequest");
    MethodDefinition? disconnectNow = mgrType.Methods.FirstOrDefault(m => m.Name == "DisconnectNow");
    MethodDefinition? getConnId = asm.MainModule.Types
        .FirstOrDefault(t => t.FullName == "CoOp.CoOpServerPlayerState")
        ?.Methods.FirstOrDefault(m => m.Name == "get_ConnectionId" && m.Parameters.Count == 0);
    if (handleJoin is null || !handleJoin.HasBody || disconnectNow is null || !disconnectNow.HasBody || getConnId is null)
    {
        return PatchResult.Failed;
    }

    FieldReference? pendingDiscField = disconnectNow.Body.Instructions
        .FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "m_pendingDisconnects")
        ?.Operand as FieldReference;
    MethodReference? dictRemoveMethod = disconnectNow.Body.Instructions
        .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "Remove" && mr.DeclaringType.Name.StartsWith("Dictionary", StringComparison.Ordinal))
        ?.Operand as MethodReference;
    if (pendingDiscField is null || dictRemoveMethod is null) return PatchResult.Failed;

    var jIns = handleJoin.Body.Instructions;
    bool alreadyRemovesPending = jIns.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_ConnectionId");
    if (alreadyRemovesPending)
    {
        already++;
    }
    else
    {
        int stConnIdx = -1;
        for (int i = 2; i < jIns.Count; i++)
        {
            if (jIns[i].OpCode == OpCodes.Stfld
                && jIns[i].Operand is FieldReference fr && fr.Name == "ConnectionPersistent"
                && jIns[i - 1].OpCode == OpCodes.Ldarg_1
                && (jIns[i - 2].OpCode == OpCodes.Ldloc_S || jIns[i - 2].OpCode == OpCodes.Ldloc))
            {
                stConnIdx = i;
                break;
            }
        }
        if (stConnIdx < 0) return PatchResult.Failed;

        VariableDefinition? playerStateVar = jIns[stConnIdx - 2].Operand as VariableDefinition;
        if (playerStateVar is null) return PatchResult.Failed;

        handleJoin.Body.SimplifyMacros();
        ILProcessor il = handleJoin.Body.GetILProcessor();

        // Reuse jIns[stConnIdx - 2] in-place so existing branch targets (e.g. from OnPlayerReconnected null-check) stay valid!
        Instruction anchor = jIns[stConnIdx - 2];
        anchor.OpCode = OpCodes.Ldarg_0;
        anchor.Operand = null;

        Instruction n1 = il.Create(OpCodes.Ldfld, pendingDiscField);
        Instruction n2 = il.Create(OpCodes.Ldloc, playerStateVar);
        Instruction n3 = il.Create(OpCodes.Callvirt, getConnId);
        Instruction n4 = il.Create(OpCodes.Callvirt, dictRemoveMethod);
        Instruction n5 = il.Create(OpCodes.Pop);
        Instruction n6 = il.Create(OpCodes.Ldloc, playerStateVar);

        il.InsertAfter(anchor, n1);
        il.InsertAfter(n1, n2);
        il.InsertAfter(n2, n3);
        il.InsertAfter(n3, n4);
        il.InsertAfter(n4, n5);
        il.InsertAfter(n5, n6);

        handleJoin.Body.OptimizeMacros();
        patched++;
    }

    // 14c. UIAllstarsCharacterScreen.EnableCoOpPanels:
    //      Clear stale CoOpSessionId when CoOpSessionManager.CoOpSessionCode is empty, so clicking
    //      "Join Hosted Run" after disconnecting from the Map doesn't bounce back to Title with
    //      "Lost track of Co-Op Session. Going back to the title".
    TypeDefinition? charScreen = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsCharacterScreen");
    MethodDefinition? enablePanels = charScreen?.Methods.FirstOrDefault(m => m.Name == "EnableCoOpPanels" && m.Parameters.Count == 0);
    FieldDefinition? coopIdField = charScreen?.Fields.FirstOrDefault(f => f.Name == "CoOpSessionId");
    MethodDefinition? getSessionCode = mgrType.Methods.FirstOrDefault(m => m.Name == "get_CoOpSessionCode" && m.Parameters.Count == 0);
    if (enablePanels is null || !enablePanels.HasBody || coopIdField is null || getSessionCode is null)
    {
        return PatchResult.Failed;
    }

    var eIns = enablePanels.Body.Instructions;
    int checkCoopIdIdx = -1;
    for (int i = 0; i < eIns.Count - 2; i++)
    {
        if (eIns[i].OpCode == OpCodes.Ldarg_0
            && eIns[i + 1].OpCode == OpCodes.Ldfld
            && eIns[i + 1].Operand is FieldReference fr && fr.Name == "CoOpSessionId"
            && eIns[i + 2].OpCode == OpCodes.Call
            && eIns[i + 2].Operand is MethodReference mr && mr.Name == "IsNullOrEmpty")
        {
            checkCoopIdIdx = i;
            break;
        }
    }
    if (checkCoopIdIdx < 0) return PatchResult.Failed;

    bool alreadyClearsStale = checkCoopIdIdx >= 7
        && eIns[checkCoopIdIdx - 6].OpCode == OpCodes.Callvirt
        && eIns[checkCoopIdIdx - 6].Operand is MethodReference cmr && cmr.Name == "get_CoOpSessionCode"
        && eIns[checkCoopIdIdx - 1].OpCode == OpCodes.Stfld
        && eIns[checkCoopIdIdx - 1].Operand is FieldReference sfr && sfr.Name == "CoOpSessionId";

    if (alreadyClearsStale)
    {
        already++;
    }
    else
    {
        MethodReference? isNullOrEmptyRef = eIns[checkCoopIdIdx + 2].Operand as MethodReference;
        if (isNullOrEmptyRef is null) return PatchResult.Failed;

        enablePanels.Body.SimplifyMacros();
        ILProcessor il = enablePanels.Body.GetILProcessor();
        Instruction anchor = eIns[checkCoopIdIdx];

        il.InsertBefore(anchor, il.Create(OpCodes.Ldloc_1));
        il.InsertBefore(anchor, il.Create(OpCodes.Callvirt, getSessionCode));
        il.InsertBefore(anchor, il.Create(OpCodes.Call, isNullOrEmptyRef));
        il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
        il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(anchor, il.Create(OpCodes.Ldstr, ""));
        il.InsertBefore(anchor, il.Create(OpCodes.Stfld, coopIdField));

        enablePanels.Body.OptimizeMacros();
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchCoOpCombatLaunchSync(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    // 15a. AppState_AllstarsMap.OnLeave:
    //      Unsubscribe OnGameInfoNotification and OnGameStopped (original OnEnter subscribed them
    //      without ever unsubscribing in OnLeave, causing 2x/3x/5x duplicate UpdateGameInfo/Ready storms!).
    TypeDefinition? mapStateType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "AppState_AllstarsMap");
    MethodDefinition? onEnter = mapStateType?.Methods.FirstOrDefault(m => m.Name == "OnEnter" && m.Parameters.Count == 0);
    MethodDefinition? onLeave = mapStateType?.Methods.FirstOrDefault(m => m.Name == "OnLeave" && m.Parameters.Count == 0);
    if (onEnter is null || !onEnter.HasBody || onLeave is null || !onLeave.HasBody) return PatchResult.Failed;

    bool alreadyUnsubscribes = onLeave.Body.Instructions.Any(i =>
        i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "remove_OnGameInfoNotification");
    if (alreadyUnsubscribes)
    {
        already++;
    }
    else
    {
        var enterIns = onEnter.Body.Instructions;
        MethodReference? cgmGet = enterIns.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "ClientGameManager" && mr.Name == "Get")?.Operand as MethodReference;
        MethodReference? gmGet = enterIns.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "GameManager" && mr.Name == "Get")?.Operand as MethodReference;
        MethodReference? handleGameInfo = enterIns.FirstOrDefault(i => i.OpCode == OpCodes.Ldftn && i.Operand is MethodReference mr && mr.Name == "HandleGameInfoNotification")?.Operand as MethodReference;
        MethodReference? handleGameStopped = enterIns.FirstOrDefault(i => i.OpCode == OpCodes.Ldftn && i.Operand is MethodReference mr && mr.Name == "HandleGameStopped")?.Operand as MethodReference;

        MethodReference? actionGameInfoCtor = null;
        MethodReference? actionGameResultCtor = null;
        for (int i = 1; i < enterIns.Count; i++)
        {
            if (enterIns[i].OpCode == OpCodes.Newobj && enterIns[i].Operand is MethodReference ctor)
            {
                if (enterIns[i - 1].OpCode == OpCodes.Ldftn && enterIns[i - 1].Operand is MethodReference fn)
                {
                    if (fn.Name == "HandleGameInfoNotification") actionGameInfoCtor = ctor;
                    else if (fn.Name == "HandleGameStopped") actionGameResultCtor = ctor;
                }
            }
        }

        MethodDefinition? removeGameInfo = asm.MainModule.Types
            .FirstOrDefault(t => t.FullName == "ClientGameManager")
            ?.Methods.FirstOrDefault(m => m.Name == "remove_OnGameInfoNotification");
        MethodDefinition? removeGameStopped = asm.MainModule.Types
            .FirstOrDefault(t => t.FullName == "GameManager")
            ?.Methods.FirstOrDefault(m => m.Name == "remove_OnGameStopped");

        if (cgmGet is null || gmGet is null || handleGameInfo is null || handleGameStopped is null
            || actionGameInfoCtor is null || actionGameResultCtor is null
            || removeGameInfo is null || removeGameStopped is null)
        {
            return PatchResult.Failed;
        }

        Instruction finalRet = onLeave.Body.Instructions[^1];
        if (finalRet.OpCode != OpCodes.Ret) return PatchResult.Failed;

        ILProcessor il = onLeave.Body.GetILProcessor();
        // ClientGameManager.Get().OnGameInfoNotification -= HandleGameInfoNotification;
        il.InsertBefore(finalRet, il.Create(OpCodes.Call, cgmGet));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldftn, handleGameInfo));
        il.InsertBefore(finalRet, il.Create(OpCodes.Newobj, actionGameInfoCtor));
        il.InsertBefore(finalRet, il.Create(OpCodes.Callvirt, removeGameInfo));
        // GameManager.Get().OnGameStopped -= HandleGameStopped;
        il.InsertBefore(finalRet, il.Create(OpCodes.Call, gmGet));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(finalRet, il.Create(OpCodes.Ldftn, handleGameStopped));
        il.InsertBefore(finalRet, il.Create(OpCodes.Newobj, actionGameResultCtor));
        il.InsertBefore(finalRet, il.Create(OpCodes.Callvirt, removeGameStopped));
        patched++;
    }

    // 15b. CoOpSessionManager.HandleCoOpMatchJoinHostRequest:
    //      Ensure the guest is in AppState_AllstarsMap (not stuck in Gear/Talents AppState_AllstarsCharacter)
    //      before calling JoinGame, so AppState_AllstarsMap.Update() always transitions them into AppState_GameLoading!
    TypeDefinition? mgrType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "CoOp.CoOpSessionManager");
    MethodDefinition? handleMatchJoin = mgrType?.Methods.FirstOrDefault(m => m.Name == "HandleCoOpMatchJoinHostRequest");
    MethodDefinition? handleGotoMap = mgrType?.Methods.FirstOrDefault(m => m.Name == "HandleUIStateGotoMapNotification");
    if (handleMatchJoin is null || !handleMatchJoin.HasBody || handleGotoMap is null || !handleGotoMap.HasBody)
    {
        return PatchResult.Failed;
    }

    bool alreadyEnsuresMap = handleMatchJoin.Body.Instructions.Any(i =>
        i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "AppState_AllstarsMap" && mr.Name == "Get");
    if (alreadyEnsuresMap)
    {
        already++;
    }
    else
    {
        MethodReference? getCurrentState = handleGotoMap.Body.Instructions
            .FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "AppState" && mr.Name == "GetCurrent")
            ?.Operand as MethodReference;
        MethodReference? mapGet = handleGotoMap.Body.Instructions
            .FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "AppState_AllstarsMap" && mr.Name == "Get")
            ?.Operand as MethodReference;
        MethodReference? mapEnter = handleGotoMap.Body.Instructions
            .FirstOrDefault(i => (i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Call) && i.Operand is MethodReference mr && mr.Name == "Enter")
            ?.Operand as MethodReference;
        MethodReference? objInequality = handleGotoMap.Body.Instructions
            .FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "UnityEngine.Object" && mr.Name == "op_Inequality")
            ?.Operand as MethodReference;

        if (getCurrentState is null || mapGet is null || mapEnter is null || objInequality is null)
        {
            return PatchResult.Failed;
        }

        handleMatchJoin.Body.SimplifyMacros();
        ILProcessor il = handleMatchJoin.Body.GetILProcessor();
        Instruction firstIns = handleMatchJoin.Body.Instructions[0];

        // if (AppState_AllstarsMap.Get() != null && AppState.GetCurrent() != AppState_AllstarsMap.Get())
        //     AppState_AllstarsMap.Get().Enter();
        il.InsertBefore(firstIns, il.Create(OpCodes.Call, mapGet));
        il.InsertBefore(firstIns, il.Create(OpCodes.Ldnull));
        il.InsertBefore(firstIns, il.Create(OpCodes.Call, objInequality));
        il.InsertBefore(firstIns, il.Create(OpCodes.Brfalse, firstIns));

        il.InsertBefore(firstIns, il.Create(OpCodes.Call, getCurrentState));
        il.InsertBefore(firstIns, il.Create(OpCodes.Call, mapGet));
        il.InsertBefore(firstIns, il.Create(OpCodes.Call, objInequality));
        il.InsertBefore(firstIns, il.Create(OpCodes.Brfalse, firstIns));

        il.InsertBefore(firstIns, il.Create(OpCodes.Call, mapGet));
        il.InsertBefore(firstIns, il.Create(OpCodes.Callvirt, mapEnter));

        handleMatchJoin.Body.OptimizeMacros();
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 2) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static PatchResult PatchEmptyMapSoftlock(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    TypeDefinition? poiType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "Progression.PointOfInterestManager");
    if (poiType is null) return PatchResult.Failed;

    MethodDefinition? updateNodes = poiType.Methods.FirstOrDefault(m => m.Name == "UpdateNodes" && m.Parameters.Count == 0);
    MethodDefinition? deserialize = poiType.Methods.FirstOrDefault(m => m.Name == "Deserialize" && m.Parameters.Count == 1);
    MethodDefinition? onNodeCompleted = poiType.Methods.FirstOrDefault(m => m.Name == "OnNodeContentCompleted" && m.Parameters.Count == 1);
    MethodDefinition? dlMissions = poiType.Methods.FirstOrDefault(m => m.Name == "DownloadedAvailableCombatMissions" && m.Parameters.Count == 1);
    MethodDefinition? rollNewNode = poiType.Methods.FirstOrDefault(m => m.Name == "RollNewNode" && m.Parameters.Count == 3);
    MethodDefinition? processNewNode = poiType.Methods.FirstOrDefault(m => m.Name == "ProcessNewNode" && m.Parameters.Count == 1);
    MethodDefinition? getReadOnly = poiType.Methods.FirstOrDefault(m => m.Name == "get_ReadOnly" && m.Parameters.Count == 0);
    if (updateNodes is null || !updateNodes.HasBody || deserialize is null || !deserialize.HasBody
        || onNodeCompleted is null || !onNodeCompleted.HasBody || dlMissions is null || !dlMissions.HasBody
        || rollNewNode is null || processNewNode is null || getReadOnly is null)
    {
        return PatchResult.Failed;
    }

    FieldDefinition? nodesField = poiType.Fields.FirstOrDefault(f => f.Name == "nodes");
    FieldDefinition? idealCountField = poiType.Fields.FirstOrDefault(f => f.Name == "idealNodeCount");
    FieldDefinition? blacklistField = poiType.Fields.FirstOrDefault(f => f.Name == "blackListedNodes");
    FieldDefinition? completedStrongholdsField = poiType.Fields.FirstOrDefault(f => f.Name == "completedStrongholds");
    FieldDefinition? strongholdTagField = poiType.Fields.FirstOrDefault(f => f.Name == "StrongholdTag");
    FieldDefinition? spawnsField = poiType.Fields.FirstOrDefault(f => f.Name == "mapNodeTemplateSpawns");
    FieldDefinition? serverMissionsField = poiType.Fields.FirstOrDefault(f => f.Name == "serverMissions");
    FieldDefinition? activeTagsField = poiType.Fields.FirstOrDefault(f => f.Name == "activeTags");
    FieldDefinition? activeBannedTagsField = poiType.Fields.FirstOrDefault(f => f.Name == "activeBannedTags");
    if (nodesField is null || idealCountField is null || blacklistField is null || completedStrongholdsField is null
        || strongholdTagField is null || spawnsField is null || serverMissionsField is null
        || activeTagsField is null || activeBannedTagsField is null)
    {
        return PatchResult.Failed;
    }

    // Grab existing module references from UpdateNodes, OnNodeContentCompleted, and DownloadedAvailableCombatMissions
    var uIns = updateNodes.Body.Instructions;
    MethodReference? nodesGetCount = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_Count" && mr.DeclaringType.FullName.Contains("PointOfInterestManager/Node"))?.Operand as MethodReference;
    MethodReference? escGet = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "Escalation.EscalationProducer" && mr.Name == "Get")?.Operand as MethodReference;
    MethodReference? escHasDoomsday = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "Escalation.EscalationProducer" && mr.Name == "HasReachedDoomsday")?.Operand as MethodReference;
    MethodReference? activeTagsGetKeys = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_Keys")?.Operand as MethodReference;
    MethodReference? chArchGet = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "ChallengeArchivist" && mr.Name == "Get")?.Operand as MethodReference;
    FieldReference? chArchAddedTags = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "addedPOIActiveTags")?.Operand as FieldReference;
    MethodReference? enumConcatStr = uIns.FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "Concat")?.Operand as MethodReference;

    MethodReference? tagContainsStr = onNodeCompleted.Body.Instructions
        .FirstOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "Contains" && mr.Parameters.Count == 2)
        ?.Operand as MethodReference;
    MethodReference? serverMissionsContainsKey = dlMissions.Body.Instructions
        .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "ContainsKey")
        ?.Operand as MethodReference;

    if (nodesGetCount is null || escGet is null || escHasDoomsday is null || activeTagsGetKeys is null
        || chArchGet is null || chArchAddedTags is null || enumConcatStr is null
        || tagContainsStr is null || serverMissionsContainsKey is null)
    {
        return PatchResult.Failed;
    }

    // 16a. Create private helper `bool RecycleExhaustedBlacklist()` on PointOfInterestManager if not yet present
    const string HelperName = "RecycleExhaustedBlacklist";
    MethodDefinition? recycleHelper = poiType.Methods.FirstOrDefault(m => m.Name == HelperName && m.Parameters.Count == 0);
    if (recycleHelper is not null)
    {
        already++;
    }
    else
    {
        TypeDefinition? mntType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "Progression.MapNodeTemplate");
        FieldDefinition? mntNodeTagsField = mntType?.Fields.FirstOrDefault(f => f.Name == "nodeTags");
        TypeDefinition? cntType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "Progression.CombatNodeTemplate");
        FieldDefinition? cntMissionIdField = cntType?.Fields.FirstOrDefault(f => f.Name == "MissionId");
        if (mntType is null || mntNodeTagsField is null || cntType is null || cntMissionIdField is null)
        {
            return PatchResult.Failed;
        }

        TypeDefinition? unityObjType = mntType.BaseType?.Resolve();
        while (unityObjType is not null && unityObjType.FullName != "UnityEngine.Object")
        {
            unityObjType = unityObjType.BaseType?.Resolve();
        }
        MethodDefinition? getNameDef = unityObjType?.Methods.FirstOrDefault(m => m.Name == "get_name" && m.Parameters.Count == 0);
        MethodDefinition? objEqualityDef = unityObjType?.Methods.FirstOrDefault(m => m.Name == "op_Equality" && m.Parameters.Count == 2);
        MethodDefinition? strEqualityDef = asm.MainModule.TypeSystem.String.Resolve()
            ?.Methods.FirstOrDefault(m => m.Name == "op_Equality" && m.Parameters.Count == 2);

        if (getNameDef is null || objEqualityDef is null || strEqualityDef is null) return PatchResult.Failed;
        if (blacklistField.FieldType is not GenericInstanceType listMntType || spawnsField.FieldType is not GenericInstanceType dictMntIntType)
        {
            return PatchResult.Failed;
        }

        TypeDefinition? listDef = listMntType.Resolve();
        TypeDefinition? dictDef = dictMntIntType.Resolve();
        MethodDefinition? listGetCountDef = listDef?.Methods.FirstOrDefault(m => m.Name == "get_Count" && m.Parameters.Count == 0);
        MethodDefinition? listGetItemDef = listDef?.Methods.FirstOrDefault(m => m.Name == "get_Item" && m.Parameters.Count == 1);
        MethodDefinition? listRemoveAtDef = listDef?.Methods.FirstOrDefault(m => m.Name == "RemoveAt" && m.Parameters.Count == 1);
        MethodDefinition? listContainsDef = listDef?.Methods.FirstOrDefault(m => m.Name == "Contains" && m.Parameters.Count == 1);
        MethodDefinition? dictRemoveDef = dictDef?.Methods.FirstOrDefault(m => m.Name == "Remove" && m.Parameters.Count == 1);
        if (listGetCountDef is null || listGetItemDef is null || listRemoveAtDef is null || listContainsDef is null || dictRemoveDef is null)
        {
            return PatchResult.Failed;
        }

        MethodReference listGetCount = MakeClosedMethod(asm.MainModule, listGetCountDef, listMntType);
        MethodReference listGetItem = MakeClosedMethod(asm.MainModule, listGetItemDef, listMntType);
        MethodReference listRemoveAt = MakeClosedMethod(asm.MainModule, listRemoveAtDef, listMntType);
        MethodReference listContains = MakeClosedMethod(asm.MainModule, listContainsDef, listMntType);
        MethodReference dictRemove = MakeClosedMethod(asm.MainModule, dictRemoveDef, dictMntIntType);
        MethodReference getNameRef = asm.MainModule.ImportReference(getNameDef);
        MethodReference objEqualityRef = asm.MainModule.ImportReference(objEqualityDef);
        MethodReference strEqualityRef = asm.MainModule.ImportReference(strEqualityDef);

        recycleHelper = new MethodDefinition(HelperName, MethodAttributes.Private | MethodAttributes.HideBySig, asm.MainModule.TypeSystem.Boolean);
        recycleHelper.Body.InitLocals = true;
        var vRecycled = new VariableDefinition(asm.MainModule.TypeSystem.Boolean); // V_0
        var vIdx = new VariableDefinition(asm.MainModule.TypeSystem.Int32);        // V_1
        var vTpl = new VariableDefinition(mntType);                                // V_2
        var vCnt = new VariableDefinition(cntType);                                // V_3
        recycleHelper.Body.Variables.Add(vRecycled);
        recycleHelper.Body.Variables.Add(vIdx);
        recycleHelper.Body.Variables.Add(vTpl);
        recycleHelper.Body.Variables.Add(vCnt);

        ILProcessor il = recycleHelper.Body.GetILProcessor();
        Instruction loopCheck = il.Create(OpCodes.Ldloc, vIdx);
        Instruction loopBody = il.Create(OpCodes.Ldarg_0);
        Instruction nextIter = il.Create(OpCodes.Ldloc, vIdx);
        Instruction doRecycle = il.Create(OpCodes.Ldarg_0);

        // bool recycled = false;
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Stloc, vRecycled));
        // int i = blackListedNodes.Count - 1;
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, blacklistField));
        il.Append(il.Create(OpCodes.Callvirt, listGetCount));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Stloc, vIdx));
        il.Append(il.Create(OpCodes.Br, loopCheck));

        // loopBody: MapNodeTemplate t = blackListedNodes[i];
        il.Append(loopBody);
        il.Append(il.Create(OpCodes.Ldfld, blacklistField));
        il.Append(il.Create(OpCodes.Ldloc, vIdx));
        il.Append(il.Create(OpCodes.Callvirt, listGetItem));
        il.Append(il.Create(OpCodes.Stloc, vTpl));

        // if (t == null) continue;
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Call, objEqualityRef));
        il.Append(il.Create(OpCodes.Brtrue, nextIter));

        // if (completedStrongholds.Contains(t)) continue;
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, completedStrongholdsField));
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Callvirt, listContains));
        il.Append(il.Create(OpCodes.Brtrue, nextIter));

        // if (t.nodeTags != null && t.nodeTags.Contains(StrongholdTag)) continue;
        Instruction afterTagCheck = il.Create(OpCodes.Ldloc, vTpl);
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Ldfld, mntNodeTagsField));
        il.Append(il.Create(OpCodes.Brfalse, afterTagCheck));
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Ldfld, mntNodeTagsField));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, strongholdTagField));
        il.Append(il.Create(OpCodes.Call, tagContainsStr));
        il.Append(il.Create(OpCodes.Brtrue, nextIter));

        // if (t.name == "Day1_ReactorIntro") continue;
        il.Append(afterTagCheck);
        il.Append(il.Create(OpCodes.Callvirt, getNameRef));
        il.Append(il.Create(OpCodes.Ldstr, "Day1_ReactorIntro"));
        il.Append(il.Create(OpCodes.Call, strEqualityRef));
        il.Append(il.Create(OpCodes.Brtrue, nextIter));

        // CombatNodeTemplate ct = t as CombatNodeTemplate;
        // if (ct != null && ct.MissionId > 0 && (serverMissions == null || !serverMissions.ContainsKey(ct.MissionId))) continue;
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Isinst, cntType));
        il.Append(il.Create(OpCodes.Stloc, vCnt));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Brfalse, doRecycle));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Ldfld, cntMissionIdField));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ble, doRecycle));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, serverMissionsField));
        il.Append(il.Create(OpCodes.Brfalse, nextIter));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, serverMissionsField));
        il.Append(il.Create(OpCodes.Ldloc, vCnt));
        il.Append(il.Create(OpCodes.Ldfld, cntMissionIdField));
        il.Append(il.Create(OpCodes.Callvirt, serverMissionsContainsKey));
        il.Append(il.Create(OpCodes.Brfalse, nextIter));

        // doRecycle: blackListedNodes.RemoveAt(i); mapNodeTemplateSpawns.Remove(t); recycled = true;
        il.Append(doRecycle);
        il.Append(il.Create(OpCodes.Ldfld, blacklistField));
        il.Append(il.Create(OpCodes.Ldloc, vIdx));
        il.Append(il.Create(OpCodes.Callvirt, listRemoveAt));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, spawnsField));
        il.Append(il.Create(OpCodes.Ldloc, vTpl));
        il.Append(il.Create(OpCodes.Callvirt, dictRemove));
        il.Append(il.Create(OpCodes.Pop));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Stloc, vRecycled));

        // nextIter: i--;
        il.Append(nextIter);
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Sub));
        il.Append(il.Create(OpCodes.Stloc, vIdx));

        // loopCheck: if (i >= 0) goto loopBody;
        il.Append(loopCheck);
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Bge, loopBody));

        // return recycled;
        il.Append(il.Create(OpCodes.Ldloc, vRecycled));
        il.Append(il.Create(OpCodes.Ret));

        recycleHelper.Body.OptimizeMacros();
        poiType.Methods.Add(recycleHelper);
        patched++;
    }

    // 16b. PointOfInterestManager.UpdateNodes:
    //      If nodes.Count == 0 && !EscalationProducer.Get().HasReachedDoomsday(), recycle exhausted blacklist and re-roll!
    bool updateAlreadyPatched = uIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == HelperName);
    if (updateAlreadyPatched)
    {
        already++;
    }
    else
    {
        Instruction origRet = uIns[^1];
        if (origRet.OpCode != OpCodes.Ret) return PatchResult.Failed;

        updateNodes.Body.SimplifyMacros();
        var vNode2 = new VariableDefinition(rollNewNode.ReturnType);
        updateNodes.Body.Variables.Add(vNode2);

        ILProcessor il = updateNodes.Body.GetILProcessor();
        // Reuse origRet in-place so existing branches (brfalse/bge -> origRet) enter the anti-softlock check!
        origRet.OpCode = OpCodes.Ldarg_0;
        origRet.Operand = null;

        Instruction finalRet = il.Create(OpCodes.Ret);
        Instruction rerollCheck = il.Create(OpCodes.Ldarg_0);
        Instruction rerollBody = il.Create(OpCodes.Ldarg_0);
        Instruction fallbackCheck = il.Create(OpCodes.Ldarg_0);

        // if (nodes.Count != 0) return;
        il.Append(il.Create(OpCodes.Ldfld, nodesField));
        il.Append(il.Create(OpCodes.Callvirt, nodesGetCount));
        il.Append(il.Create(OpCodes.Brtrue, finalRet));

        // if (EscalationProducer.Get().HasReachedDoomsday()) return;
        il.Append(il.Create(OpCodes.Call, escGet));
        il.Append(il.Create(OpCodes.Callvirt, escHasDoomsday));
        il.Append(il.Create(OpCodes.Brtrue, finalRet));

        // if (!RecycleExhaustedBlacklist()) goto fallbackCheck;
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, recycleHelper));
        il.Append(il.Create(OpCodes.Brfalse, fallbackCheck));

        // while (nodes.Count < idealNodeCount && !EscalationProducer.Get().HasReachedDoomsday())
        il.Append(il.Create(OpCodes.Br, rerollCheck));
        il.Append(rerollBody);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, activeTagsField));
        il.Append(il.Create(OpCodes.Callvirt, activeTagsGetKeys));
        il.Append(il.Create(OpCodes.Call, chArchGet));
        il.Append(il.Create(OpCodes.Ldfld, chArchAddedTags));
        il.Append(il.Create(OpCodes.Call, enumConcatStr));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, activeTagsField));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, activeBannedTagsField));
        il.Append(il.Create(OpCodes.Call, rollNewNode));
        il.Append(il.Create(OpCodes.Stloc, vNode2));
        il.Append(il.Create(OpCodes.Ldloc, vNode2));
        il.Append(il.Create(OpCodes.Brfalse, fallbackCheck));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldloc, vNode2));
        il.Append(il.Create(OpCodes.Call, processNewNode));

        il.Append(rerollCheck);
        il.Append(il.Create(OpCodes.Ldfld, nodesField));
        il.Append(il.Create(OpCodes.Callvirt, nodesGetCount));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldfld, idealCountField));
        il.Append(il.Create(OpCodes.Bge, fallbackCheck));
        il.Append(il.Create(OpCodes.Call, escGet));
        il.Append(il.Create(OpCodes.Callvirt, escHasDoomsday));
        il.Append(il.Create(OpCodes.Brfalse, rerollBody));

        // Last-resort fallback: if nodes.Count == 0 still, roll directly from ["CombatMission"] ignoring idealCounts & bannedTags
        il.Append(fallbackCheck);
        il.Append(il.Create(OpCodes.Ldfld, nodesField));
        il.Append(il.Create(OpCodes.Callvirt, nodesGetCount));
        il.Append(il.Create(OpCodes.Brtrue, finalRet));

        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldc_I4_1));
        il.Append(il.Create(OpCodes.Newarr, asm.MainModule.TypeSystem.String));
        il.Append(il.Create(OpCodes.Dup));
        il.Append(il.Create(OpCodes.Ldc_I4_0));
        il.Append(il.Create(OpCodes.Ldstr, "CombatMission"));
        il.Append(il.Create(OpCodes.Stelem_Ref));
        il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Call, rollNewNode));
        il.Append(il.Create(OpCodes.Stloc, vNode2));
        il.Append(il.Create(OpCodes.Ldloc, vNode2));
        il.Append(il.Create(OpCodes.Brfalse, finalRet));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Ldloc, vNode2));
        il.Append(il.Create(OpCodes.Call, processNewNode));

        il.Append(finalRet);
        updateNodes.Body.OptimizeMacros();
        patched++;
    }

    // 16c. PointOfInterestManager.Deserialize:
    //      If loading a previously softlocked save with nodes.Count == 0 before Doomsday (and !ReadOnly), call UpdateNodes()!
    var dIns = deserialize.Body.Instructions;
    bool deserAlreadyPatched = dIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "UpdateNodes");
    if (deserAlreadyPatched)
    {
        already++;
    }
    else
    {
        int onDeserLoadIdx = -1;
        for (int i = 1; i < dIns.Count; i++)
        {
            if (dIns[i - 1].OpCode == OpCodes.Ldarg_0
                && dIns[i].OpCode == OpCodes.Ldfld
                && dIns[i].Operand is FieldReference fr && fr.Name == "OnDeserialized")
            {
                onDeserLoadIdx = i - 1;
                break;
            }
        }
        if (onDeserLoadIdx < 0) return PatchResult.Failed;

        deserialize.Body.SimplifyMacros();
        ILProcessor il = deserialize.Body.GetILProcessor();

        // Reuse dIns[onDeserLoadIdx] in-place so `leave.s IL_01dd` jumps cleanly into our check!
        Instruction anchor = dIns[onDeserLoadIdx];
        Instruction invokeOnDeser = il.Create(OpCodes.Ldarg_0);

        // anchor is already Ldarg_0 -> check if (!ReadOnly && nodes.Count == 0 && !HasReachedDoomsday()) UpdateNodes();
        Instruction[] inserted =
        [
            il.Create(OpCodes.Call, getReadOnly),
            il.Create(OpCodes.Brtrue, invokeOnDeser),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, nodesField),
            il.Create(OpCodes.Callvirt, nodesGetCount),
            il.Create(OpCodes.Brtrue, invokeOnDeser),
            il.Create(OpCodes.Call, escGet),
            il.Create(OpCodes.Callvirt, escHasDoomsday),
            il.Create(OpCodes.Brtrue, invokeOnDeser),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Call, updateNodes),
            invokeOnDeser
        ];

        Instruction prev = anchor;
        foreach (Instruction next in inserted)
        {
            il.InsertAfter(prev, next);
            prev = next;
        }

        deserialize.Body.OptimizeMacros();
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

static MethodReference MakeClosedMethod(ModuleDefinition module, MethodDefinition methodDef, GenericInstanceType closedDeclaringType)
{
    TypeReference returnType = methodDef.ReturnType is GenericParameter
        ? methodDef.ReturnType
        : module.ImportReference(methodDef.ReturnType);
    var methodRef = new MethodReference(methodDef.Name, returnType, closedDeclaringType)
    {
        HasThis = methodDef.HasThis,
        ExplicitThis = methodDef.ExplicitThis,
        CallingConvention = methodDef.CallingConvention
    };
    foreach (ParameterDefinition p in methodDef.Parameters)
    {
        TypeReference paramType = p.ParameterType is GenericParameter ? p.ParameterType : module.ImportReference(p.ParameterType);
        methodRef.Parameters.Add(new ParameterDefinition(paramType));
    }
    return methodRef;
}

static PatchResult PatchMissionAcceptButton(AssemblyDefinition asm)
{
    int patched = 0;
    int already = 0;

    TypeDefinition? mapScreen = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsMapScreen");
    TypeDefinition? infoBoxType = asm.MainModule.Types.FirstOrDefault(t => t.FullName == "UIAllstarsMapPOIInfoBox");
    if (mapScreen is null || infoBoxType is null) return PatchResult.Failed;

    // 17a. UIAllstarsMapScreen/<>c__DisplayClass*::<ConfigurePOI>b__0:
    //      Pass showNegotiatingIndicator = false to OpenAllstarsMapPOIInfoBox and remove the immediate StartButtonClicked() call
    //      so the Mission Accept (startButton) popup stays open until the player clicks Accept (or clicks outside to cancel).
    MethodDefinition? clickLambda = null;
    foreach (TypeDefinition nt in mapScreen.NestedTypes)
    {
        foreach (MethodDefinition m in nt.Methods.Where(m => m.HasBody))
        {
            if (m.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "OpenAllstarsMapPOIInfoBox"))
            {
                clickLambda = m;
                break;
            }
        }
        if (clickLambda is not null) break;
    }
    if (clickLambda is null) return PatchResult.Failed;

    var cIns = clickLambda.Body.Instructions;
    int openIdx = -1;
    for (int i = 0; i < cIns.Count; i++)
    {
        if (cIns[i].OpCode == OpCodes.Call && cIns[i].Operand is MethodReference mr && mr.Name == "OpenAllstarsMapPOIInfoBox")
        {
            openIdx = i;
            break;
        }
    }
    if (openIdx < 2) return PatchResult.Failed;

    bool lambdaAlreadyPatched = cIns[openIdx - 1].OpCode == OpCodes.Ldc_I4_0
        && !cIns.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "StartButtonClicked");
    if (lambdaAlreadyPatched)
    {
        already++;
    }
    else
    {
        // Replace `ldloc.0; callvirt IsSoloOrHosting` before OpenAllstarsMapPOIInfoBox with `nop; ldc.i4.0`
        if (cIns[openIdx - 1].OpCode != OpCodes.Callvirt
            || cIns[openIdx - 1].Operand is not MethodReference isHostMr
            || isHostMr.Name != "IsSoloOrHosting")
        {
            return PatchResult.Failed;
        }

        cIns[openIdx - 2].OpCode = OpCodes.Nop;
        cIns[openIdx - 2].Operand = null;
        cIns[openIdx - 1].OpCode = OpCodes.Ldc_I4_0;
        cIns[openIdx - 1].Operand = null;

        // NOP out everything between `stfld nodeInfoBox` and the final `ret` (removes `if (IsSoloOrHosting()) StartButtonClicked();`)
        int stBoxIdx = -1;
        for (int i = openIdx + 1; i < cIns.Count; i++)
        {
            if (cIns[i].OpCode == OpCodes.Stfld && cIns[i].Operand is FieldReference fr && fr.Name == "nodeInfoBox")
            {
                stBoxIdx = i;
                break;
            }
        }
        if (stBoxIdx < 0 || cIns[^1].OpCode != OpCodes.Ret) return PatchResult.Failed;

        for (int i = stBoxIdx + 1; i < cIns.Count - 1; i++)
        {
            cIns[i].OpCode = OpCodes.Nop;
            cIns[i].Operand = null;
        }
        patched++;
    }

    // 17b. UIAllstarsMapScreen.StartButtonClicked:
    //      - Guard against double-click / double-invocation if nodeInfoBox == null or nodeInfoBox.isGameAcceptedAndLoading is true.
    //      - For Recon/Store: CloseDialog(nodeInfoBox) and clear nodeInfoBox = null so a second invocation cannot re-run StartNode.
    //      - For CombatNode: call nodeInfoBox.ShowNegotiatingIndicator() so the Accept button hides and the loading spinner shows.
    MethodDefinition? startBtnClicked = mapScreen.Methods.FirstOrDefault(m => m.Name == "StartButtonClicked" && m.Parameters.Count == 0);
    MethodDefinition? mapScreenGet = mapScreen.Methods.FirstOrDefault(m => m.Name == "Get" && m.Parameters.Count == 0);
    FieldDefinition? nodeInfoBoxField = mapScreen.Fields.FirstOrDefault(f => f.Name == "nodeInfoBox");
    MethodDefinition? showNegMethod = infoBoxType.Methods.FirstOrDefault(m => m.Name == "ShowNegotiatingIndicator" && m.Parameters.Count == 0);
    MethodDefinition? getAcceptedLoading = infoBoxType.Methods.FirstOrDefault(m => m.Name == "get_isGameAcceptedAndLoading" && m.Parameters.Count == 0);
    if (startBtnClicked is null || !startBtnClicked.HasBody || mapScreenGet is null || nodeInfoBoxField is null || showNegMethod is null || getAcceptedLoading is null)
    {
        return PatchResult.Failed;
    }

    var sIns = startBtnClicked.Body.Instructions;
    bool startBtnAlreadyPatched = sIns.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "ShowNegotiatingIndicator")
        && sIns.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "nodeInfoBox");
    if (startBtnAlreadyPatched)
    {
        already++;
    }
    else
    {
        TypeDefinition? unityObjType = infoBoxType.BaseType?.Resolve();
        while (unityObjType is not null && unityObjType.FullName != "UnityEngine.Object")
        {
            unityObjType = unityObjType.BaseType?.Resolve();
        }
        MethodDefinition? opInequalityDef = unityObjType?.Methods.FirstOrDefault(m => m.Name == "op_Inequality" && m.Parameters.Count == 2);
        MethodDefinition? opEqualityDef = unityObjType?.Methods.FirstOrDefault(m => m.Name == "op_Equality" && m.Parameters.Count == 2);
        if (opInequalityDef is null || opEqualityDef is null) return PatchResult.Failed;
        MethodReference opInequalityRef = asm.MainModule.ImportReference(opInequalityDef);
        MethodReference opEqualityRef = asm.MainModule.ImportReference(opEqualityDef);

        startBtnClicked.Body.SimplifyMacros();
        ILProcessor il = startBtnClicked.Body.GetILProcessor();
        Instruction finalRet = sIns[^1];
        if (finalRet.OpCode != OpCodes.Ret) return PatchResult.Failed;

        // If upgrading from previous Patch 17b (already has ShowNegotiatingIndicator), just ensure null-guard returns and CloseDialog clears nodeInfoBox
        bool hasShowNeg = sIns.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "ShowNegotiatingIndicator");
        if (!hasShowNeg)
        {
            int storeBrIdx = -1;
            for (int i = 1; i < sIns.Count - 1; i++)
            {
                if (sIns[i - 1].OpCode == OpCodes.Isinst
                    && sIns[i - 1].Operand is TypeReference tr && tr.FullName == "Progression.StoreNode"
                    && (sIns[i].OpCode == OpCodes.Brfalse || sIns[i].OpCode == OpCodes.Brfalse_S))
                {
                    storeBrIdx = i;
                    break;
                }
            }
            if (storeBrIdx < 0 || sIns[storeBrIdx].Operand is not Instruction startNodeAnchor) return PatchResult.Failed;

            // 1) Top guard: if (nodeInfoBox == null || nodeInfoBox.isGameAcceptedAndLoading) return;
            Instruction origFirst = sIns[0];
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, nodeInfoBoxField));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldnull));
            il.InsertBefore(origFirst, il.Create(OpCodes.Call, opEqualityRef));
            il.InsertBefore(origFirst, il.Create(OpCodes.Brtrue, finalRet));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(origFirst, il.Create(OpCodes.Ldfld, nodeInfoBoxField));
            il.InsertBefore(origFirst, il.Create(OpCodes.Callvirt, getAcceptedLoading));
            il.InsertBefore(origFirst, il.Create(OpCodes.Brtrue, finalRet));

            // 2) After CloseDialog (Recon/Store), set nodeInfoBox = null and jump to startNodeAnchor;
            //    else (CombatNode), call nodeInfoBox.ShowNegotiatingIndicator().
            Instruction combatElseStart = il.Create(OpCodes.Ldarg_0);
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldnull));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Stfld, nodeInfoBoxField));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Br, startNodeAnchor));
            il.InsertBefore(startNodeAnchor, combatElseStart);
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldfld, nodeInfoBoxField));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldnull));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Call, opInequalityRef));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Brfalse, startNodeAnchor));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Ldfld, nodeInfoBoxField));
            il.InsertBefore(startNodeAnchor, il.Create(OpCodes.Callvirt, showNegMethod));

            foreach (Instruction ins in sIns)
            {
                if (ins.OpCode == OpCodes.Brfalse && ReferenceEquals(ins.Operand, startNodeAnchor))
                {
                    int idx = sIns.IndexOf(ins);
                    if (idx > 0 && sIns[idx - 1].OpCode == OpCodes.Isinst)
                    {
                        ins.Operand = combatElseStart;
                        break;
                    }
                }
            }
        }
        else
        {
            // Upgrade previous 17b: make top null-check return early on null & clear nodeInfoBox = null right after CloseDialog
            if (sIns.Count > 4 && sIns[3].OpCode == OpCodes.Call && sIns[3].Operand is MethodReference mr && mr.Name == "op_Inequality" && sIns[4].OpCode == OpCodes.Brfalse)
            {
                sIns[3].Operand = opEqualityRef;
                sIns[4].OpCode = OpCodes.Brtrue;
                sIns[4].Operand = finalRet;
            }
            Instruction? closeCall = sIns.FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference cmr && cmr.Name == "CloseDialog");
            if (closeCall is null) return PatchResult.Failed;
            Instruction n1 = il.Create(OpCodes.Ldarg_0);
            Instruction n2 = il.Create(OpCodes.Ldnull);
            Instruction n3 = il.Create(OpCodes.Stfld, nodeInfoBoxField);
            il.InsertAfter(closeCall, n1);
            il.InsertAfter(n1, n2);
            il.InsertAfter(n2, n3);
        }

        startBtnClicked.Body.OptimizeMacros();
        patched++;
    }

    // 17c. UIAllstarsMapPOIInfoBox.Start:
    //      - Lower alphaHitTestMinimumThreshold from 1.0f to 0.1f so anti-aliased sprite edges don't reject clicks.
    //      - Re-enable the inactive CornerConfirmButton GameObject (SetActive(true), interactable = true, SetAsLastSibling()).
    //      - Wire startButton.onClick directly to UIAllstarsMapScreen.Get().StartButtonClicked() so clicking Accept always launches!
    MethodDefinition? boxStart = infoBoxType.Methods.FirstOrDefault(m => m.Name == "Start" && m.Parameters.Count == 0);
    FieldDefinition? startBtnField = infoBoxType.Fields.FirstOrDefault(f => f.Name == "startButton");
    if (boxStart is null || !boxStart.HasBody || startBtnField is null) return PatchResult.Failed;

    var bIns = boxStart.Body.Instructions;
    bool startBtnWiredPatched = bIns.Any(i => i.OpCode == OpCodes.Ldftn && i.Operand is MethodReference mr && mr.Name == "StartButtonClicked");
    if (startBtnWiredPatched)
    {
        already++;
    }
    else
    {
        int alphaIdx = -1;
        for (int i = 0; i < bIns.Count; i++)
        {
            if (bIns[i].OpCode == OpCodes.Callvirt && bIns[i].Operand is MethodReference mr && mr.Name == "set_alphaHitTestMinimumThreshold")
            {
                alphaIdx = i;
                break;
            }
        }
        if (alphaIdx < 1) return PatchResult.Failed;

        // Change alphaHitTestMinimumThreshold from 1.0f to 0.1f
        if (bIns[alphaIdx - 1].OpCode == OpCodes.Ldc_R4)
        {
            bIns[alphaIdx - 1].Operand = 0.1f;
        }

        MethodReference? getGameObjectRef = bIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_gameObject")
            ?.Operand as MethodReference;
        MethodReference? getTransformRef = bIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_transform")
            ?.Operand as MethodReference;
        MethodReference? getOnClickRef = bIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_onClick")
            ?.Operand as MethodReference;
        MethodReference? unityActionCtorRef = bIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference mr && mr.DeclaringType.FullName == "UnityEngine.Events.UnityAction")
            ?.Operand as MethodReference;
        MethodReference? addListenerRef = bIns
            .FirstOrDefault(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "AddListener")
            ?.Operand as MethodReference;

        TypeDefinition? goType = getGameObjectRef?.ReturnType.Resolve();
        MethodDefinition? setActiveDef = goType?.Methods.FirstOrDefault(m => m.Name == "SetActive" && m.Parameters.Count == 1);
        TypeDefinition? transformType = getTransformRef?.ReturnType.Resolve();
        MethodDefinition? setAsLastSiblingDef = transformType?.Methods.FirstOrDefault(m => m.Name == "SetAsLastSibling" && m.Parameters.Count == 0);
        TypeDefinition? selectableType = startBtnField.FieldType.Resolve()?.BaseType?.Resolve();
        MethodDefinition? setInteractableDef = selectableType?.Methods.FirstOrDefault(m => m.Name == "set_interactable" && m.Parameters.Count == 1);

        if (getGameObjectRef is null || getTransformRef is null || getOnClickRef is null
            || unityActionCtorRef is null || addListenerRef is null
            || setActiveDef is null || setAsLastSiblingDef is null || setInteractableDef is null)
        {
            return PatchResult.Failed;
        }

        MethodReference setActiveRef = asm.MainModule.ImportReference(setActiveDef);
        MethodReference setAsLastSiblingRef = asm.MainModule.ImportReference(setAsLastSiblingDef);
        MethodReference setInteractableRef = asm.MainModule.ImportReference(setInteractableDef);

        boxStart.Body.SimplifyMacros();
        ILProcessor il = boxStart.Body.GetILProcessor();

        bool alreadyHasSetActive = bIns.Any(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "SetActive");
        Instruction anchor = bIns[alphaIdx];

        var toInsert = new List<Instruction>();
        if (!alreadyHasSetActive)
        {
            // startButton.gameObject.SetActive(true);
            toInsert.Add(il.Create(OpCodes.Ldarg_0));
            toInsert.Add(il.Create(OpCodes.Ldfld, startBtnField));
            toInsert.Add(il.Create(OpCodes.Callvirt, getGameObjectRef));
            toInsert.Add(il.Create(OpCodes.Ldc_I4_1));
            toInsert.Add(il.Create(OpCodes.Callvirt, setActiveRef));
            // startButton.interactable = true;
            toInsert.Add(il.Create(OpCodes.Ldarg_0));
            toInsert.Add(il.Create(OpCodes.Ldfld, startBtnField));
            toInsert.Add(il.Create(OpCodes.Ldc_I4_1));
            toInsert.Add(il.Create(OpCodes.Callvirt, setInteractableRef));
        }

        // startButton.transform.SetAsLastSibling();
        toInsert.Add(il.Create(OpCodes.Ldarg_0));
        toInsert.Add(il.Create(OpCodes.Ldfld, startBtnField));
        toInsert.Add(il.Create(OpCodes.Callvirt, getTransformRef));
        toInsert.Add(il.Create(OpCodes.Callvirt, setAsLastSiblingRef));

        // startButton.onClick.AddListener(UIAllstarsMapScreen.Get().StartButtonClicked);
        toInsert.Add(il.Create(OpCodes.Ldarg_0));
        toInsert.Add(il.Create(OpCodes.Ldfld, startBtnField));
        toInsert.Add(il.Create(OpCodes.Callvirt, getOnClickRef));
        toInsert.Add(il.Create(OpCodes.Call, mapScreenGet));
        toInsert.Add(il.Create(OpCodes.Ldftn, startBtnClicked));
        toInsert.Add(il.Create(OpCodes.Newobj, unityActionCtorRef));
        toInsert.Add(il.Create(OpCodes.Callvirt, addListenerRef));

        Instruction prev = anchor;
        foreach (Instruction next in toInsert)
        {
            il.InsertAfter(prev, next);
            prev = next;
        }

        boxStart.Body.OptimizeMacros();
        patched++;
    }

    if (patched > 0) return PatchResult.Applied;
    if (already == 3) return PatchResult.AlreadyPatched;
    return PatchResult.Failed;
}

enum PatchResult
{
    Failed,
    Applied,
    AlreadyPatched
}
