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

    PatchResult[] allResults = [p1, p2, p3, p4, p5, p6, p7, p8, p9, p10, p11, p12, p13, p14, p15];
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

enum PatchResult
{
    Failed,
    Applied,
    AlreadyPatched
}
