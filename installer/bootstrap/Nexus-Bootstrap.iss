; Nexus web installer (Inno Setup 6) - the small executable hellonexus.com
; hands out. It carries no payload: on Install it downloads the current
; Nexus-Setup.exe (the full offline installer every release publishes) plus
; that release's SHA256SUMS, verifies the hash, and runs it.
;
;   Compile: ISCC.exe /DChannel=stable Nexus-Bootstrap.iss
;            ISCC.exe /DChannel=beta   Nexus-Bootstrap.iss
;   Output:  installer\output\Nexus-Installer.exe / Nexus-Installer-Beta.exe
;   Usually via ..\build-installer.ps1 -Bootstrap, which builds both.
;
; Built and signed ONCE, reused unchanged across releases: SmartScreen keys
; reputation on the downloaded file's hash (see ..\README.md, "Web
; installers"). Rebuild ONLY when this script changes, and bump StubVersion -
; a rebuild is a new hash starting from zero.
;
; Channel selects which release the site's redirects resolve: stable takes
; the newest non-prerelease, beta the highest prerelease.
; The installed service then derives its own update channel from the
; version it received (UpdateService.ResolveChannelForBuild).

#ifndef Channel
  #define Channel "stable"
#endif
#ifndef BaseUrl
  #define BaseUrl "https://hellonexus.com"
#endif
#if Channel == "beta"
  #define StubName "Nexus-Installer-Beta"
  #define StubTitle "Nexus Beta"
#elif Channel == "stable"
  #define StubName "Nexus-Installer"
  #define StubTitle "Nexus"
#else
  #error Channel must be "stable" or "beta"
#endif
; Bump on any change to this script; it is the only version this file has.
#define StubVersion "1.0.3"
#define AntivirusDocsUrl "https://hellonexus.com/docs/troubleshooting/antivirus"
#define PayloadName "Nexus-Setup.exe"
; AppId of ..\Nexus.iss: its uninstall key holds the install location.
#define PayloadAppId "{8F2E3A4D-9C5B-4E7A-B1F8-3C2A5E9D0F12}"
#define SumsName "SHA256SUMS"
; Overridable so a trial build can pin one release's GitHub asset URLs
; directly, bypassing the site's resolver.
#ifndef SumsUrl
  #define SumsUrl BaseUrl + "/download/offline/sha256sums?channel=" + Channel
#endif
#ifndef PayloadUrl
  #define PayloadUrl BaseUrl + "/download/offline/windows?channel=" + Channel
#endif

[Setup]
AppName={#StubTitle}
AppVersion={#StubVersion}
VersionInfoVersion={#StubVersion}.0
AppPublisher=Nexus
AppPublisherURL=https://hellonexus.com
AppSupportURL=https://hellonexus.com
; Nothing is installed by this wizard itself: no app dir, no uninstaller,
; no registry. The downloaded Nexus-Setup.exe owns all of that.
CreateAppDir=no
Uninstallable=no
DisableWelcomePage=no
DisableReadyPage=no
DisableProgramGroupPage=yes
DisableFinishedPage=yes
; The stub runs unelevated; Nexus-Setup.exe carries requireAdministrator, so
; the ShellExec in CurStepChanged raises the single UAC prompt with its publisher.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
OutputBaseFilename={#StubName}
OutputDir=..\output
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardSmallImageFile=..\logo-small.bmp
SetupIconFile=..\..\icon.ico
ShowLanguageDialog=no
SetupLogging=yes
; build-installer.ps1 -Sign defines EnableSigning and the nexussign tool via /S.
#ifdef EnableSigning
SignTool=nexussign
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel2=This will download the latest [name] release from hellonexus.com and start its installer.%n%nAn internet connection is required. Click Next to continue.
WizardReady=Ready to Download
ReadyLabel1=Setup will download the latest [name] release and start its installer.
ReadyLabel2a=Click Install to continue, or click Back to review the settings.
ReadyLabel2b=Click Install to continue.

[Code]
// Native Authenticode verification before running the downloaded payload,
// matching Nexus.iss's WebView2 check so the stub spawns no scripting host.
// Declarations assume Setup is a 32-bit process (Inno Setup 6).
type
  TTrustGuid = record
    D1, D2, D3, D4: Cardinal;
  end;
  TTrustFileInfo = record
    Size, FilePath, FileHandle, KnownSubject: Cardinal;
  end;
  TTrustData = record
    Size, PolicyData, SipData, UIChoice, Revocation, UnionChoice, FileInfo,
    StateAction, StateData, UrlRef, ProvFlags, UIContext, SigSettings: Cardinal;
  end;

procedure NxCopyMemory(var Dest: Cardinal; Src, Len: Cardinal);
  external 'RtlMoveMemory@kernel32.dll stdcall';
function NxNextChar(const S: String): Cardinal;
  external 'CharNextW@user32.dll stdcall';
function NxRecordNext(var R: TTrustFileInfo): Cardinal;
  external 'CharNextW@user32.dll stdcall';
function NxVerifyTrust(Wnd: Cardinal; var Action: TTrustGuid; var Data: TTrustData): Integer;
  external 'WinVerifyTrust@wintrust.dll stdcall delayload';
function NxProvData(State: Cardinal): Cardinal;
  external 'WTHelperProvDataFromStateData@wintrust.dll stdcall delayload';
function NxProvSigner(Prov, Index, Counter, CounterIndex: Cardinal): Cardinal;
  external 'WTHelperGetProvSignerFromChain@wintrust.dll stdcall delayload';
function NxProvCert(Signer, Index: Cardinal): Cardinal;
  external 'WTHelperGetProvCertFromChain@wintrust.dll stdcall delayload';
function NxCertName(Cert, NameType, Flags: Cardinal; var TypePara: Cardinal; Name, Chars: Cardinal): Cardinal;
  external 'CertGetNameStringW@crypt32.dll stdcall delayload';

const
  WTD_UI_NONE = 2;
  WTD_CHOICE_FILE = 1;
  WTD_STATEACTION_VERIFY = 1;
  WTD_STATEACTION_CLOSE = 2;
  CERT_NAME_RDN_TYPE = 2;
  CERT_NAME_ISSUER_FLAG = 1;
  CERT_X500_NAME_STR = 3;
  ExpectedSignerOrg = 'O=American Future Technology Corp';
  ExpectedIssuerOrg = 'O=Microsoft Corporation';

var
  DownloadPage: TDownloadWizardPage;

function NewBuffer(Chars: Integer): String;
var
  I: Integer;
begin
  SetLength(Result, Chars);
  for I := 1 to Chars do Result[I] := ' ';
end;

function BufferAddress(const Buf: String): Cardinal;
begin
  Result := NxNextChar(Buf) - 2;
end;

// Exact RDN match in a comma-delimited X.500 name string so a prefix/suffix
// spoof (e.g. "O=American Future Technology Corp Evil") cannot match.
function X500HasRdn(const Dn, ExpectedRdn: String): Boolean;
var
  Haystack, Needle: String;
begin
  Haystack := ', ' + AnsiLowercase(Dn) + ',';
  Needle := ', ' + AnsiLowercase(ExpectedRdn) + ',';
  Result := Pos(Needle, Haystack) > 0;
end;

// Verifies the downloaded Nexus-Setup.exe has a valid OS-trusted Authenticode
// signature issued by Microsoft Trusted Signing to our publisher organization
// before ShellExec elevates it.
function PayloadSignatureTrusted(const Path: String): Boolean;
var
  Action: TTrustGuid;
  Data: TTrustData;
  FileInfo: TTrustFileInfo;
  Prov, Signer, CertCtx, CertPtr, TypePara: Cardinal;
  SubjectBuf, IssuerBuf, SubjectStr, IssuerStr: String;
  SubjectChars, IssuerChars: Cardinal;
begin
  Result := False;
  if not FileExists(Path) then
  begin
    Log('Payload signature check failed: file missing at ' + Path);
    Exit;
  end;
  Action.D1 := $00AAC56B;
  Action.D2 := $11D0CD44;
  Action.D3 := $C000C28C;
  Action.D4 := $EE95C24F;
  FileInfo.Size := 16;
  FileInfo.FilePath := BufferAddress(Path);
  FileInfo.FileHandle := 0;
  FileInfo.KnownSubject := 0;
  Data.Size := 52;
  Data.PolicyData := 0;
  Data.SipData := 0;
  Data.UIChoice := WTD_UI_NONE;
  Data.Revocation := 0;
  Data.UnionChoice := WTD_CHOICE_FILE;
  Data.StateAction := WTD_STATEACTION_VERIFY;
  Data.StateData := 0;
  Data.UrlRef := 0;
  Data.ProvFlags := 0;
  Data.UIContext := 0;
  Data.SigSettings := 0;
  Data.FileInfo := 0;
  try
    Data.FileInfo := NxRecordNext(FileInfo) - 2;
    if NxVerifyTrust($FFFFFFFF, Action, Data) = 0 then
    begin
      Prov := NxProvData(Data.StateData);
      Signer := 0;
      if Prov <> 0 then Signer := NxProvSigner(Prov, 0, 0, 0);
      if Signer <> 0 then CertPtr := NxProvCert(Signer, 0) else CertPtr := 0;
      if CertPtr <> 0 then
      begin
        CertCtx := 0;
        NxCopyMemory(CertCtx, CertPtr + 4, 4);
        if CertCtx <> 0 then
        begin
          TypePara := CERT_X500_NAME_STR;
          SubjectBuf := NewBuffer(512);
          SubjectChars := NxCertName(CertCtx, CERT_NAME_RDN_TYPE, 0, TypePara, BufferAddress(SubjectBuf), 512);
          IssuerBuf := NewBuffer(512);
          IssuerChars := NxCertName(CertCtx, CERT_NAME_RDN_TYPE, CERT_NAME_ISSUER_FLAG, TypePara, BufferAddress(IssuerBuf), 512);
          if (SubjectChars > 1) and (IssuerChars > 1) then
          begin
            SubjectStr := Copy(SubjectBuf, 1, SubjectChars - 1);
            IssuerStr := Copy(IssuerBuf, 1, IssuerChars - 1);
            Result := X500HasRdn(SubjectStr, ExpectedSignerOrg) and X500HasRdn(IssuerStr, ExpectedIssuerOrg);
            Log('Payload signer subject: ' + SubjectStr);
            Log('Payload signer issuer: ' + IssuerStr);
          end;
        end;
      end;
    end;
  finally
    Data.StateAction := WTD_STATEACTION_CLOSE;
    NxVerifyTrust($FFFFFFFF, Action, Data);
  end;
  Log('Payload Authenticode signature trusted=' + IntToStr(Integer(Result)));
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  if Progress = ProgressMax then
    Log(Format('Downloaded %s (%d bytes)', [FileName, ProgressMax]));
  Result := True;
end;

// Antivirus false positives quarantine the freshly downloaded payload. Every
// stub run downloads a NEW copy into a new temp folder, so restoring or
// excluding the old file never helps; the offline installer is one file the
// user can keep and allow.
function AntivirusMessage(): String;
begin
  Result := 'Security software on this PC likely blocked or removed {#PayloadName} while Nexus was installing. '
    + 'This is almost always a false positive: Nexus is digitally signed and safe.'#13#10#13#10
    + 'To finish installing:'#13#10
    + '  1. Download the offline installer from {#PayloadUrl}'#13#10
    + '  2. In your antivirus, allow or restore that file.'#13#10
    + '  3. Run it.'#13#10#13#10
    + 'Restoring the file this window downloaded will not help, because each run downloads a new copy.';
end;

// Learn more asks again, so the user can still download. Silent runs log only
// and show no box (also under /SUPPRESSMSGBOXES); the caller still fails.
procedure ShowAntivirusBlock();
var
  ErrCode: Integer;
  Btns: TArrayOfString;
  Choice: Integer;
begin
  Log(AntivirusMessage());
  if WizardSilent then
    Exit;
  SetArrayLength(Btns, 3);
  Btns[0] := 'Download the offline installer';
  Btns[1] := 'Learn more';
  Btns[2] := 'Close';
  repeat
    Choice := SuppressibleTaskDialogMsgBox('Nexus could not finish installing',
      AntivirusMessage(), mbError, MB_YESNOCANCEL, Btns, 0, IDCANCEL);
    if Choice = IDYES then
      ShellExec('open', '{#PayloadUrl}', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode)
    else if Choice = IDNO then
      ShellExec('open', '{#AntivirusDocsUrl}', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
  until Choice <> IDNO;
end;

// The literal text of an Inno message before its first placeholder.
function MessageLead(const Id: TSetupMessageID): String;
var
  P: Integer;
begin
  Result := SetupMessage(Id);
  P := Pos('%', Result);
  if P > 0 then
    Result := Copy(Result, 1, P - 1);
end;

// A payload-phase error that is clearly not a scanner touching the file: a
// failed or mismatched transfer, identified by Inno's own English message
// text (this stub ships English only) plus the HTTP client's wording.
// Everything else in that phase (rename, open, hash read failures) is treated
// as a file block.
function IsTransferError(const Msg: String): Boolean;
begin
  Result := (Pos(MessageLead(msgErrorDownloadFailed), Msg) > 0) or
            (Pos(MessageLead(msgErrorDownloadSizeFailed), Msg) > 0) or
            (Pos(MessageLead(msgErrorFileSize), Msg) > 0) or
            (Pos(MessageLead(msgErrorProgress), Msg) > 0) or
            (Pos(SetupMessage(msgVerificationFileHashIncorrect), Msg) > 0) or
            (Pos('Error sending data', Msg) > 0) or
            (Pos('Error receiving data', Msg) > 0) or
            (Pos('Error reading data', Msg) > 0) or
            (Pos('Error querying', Msg) > 0);
end;

procedure InitializeWizard();
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), @OnDownloadProgress);
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := 'Release channel:' + NewLine + Space + '{#Channel}' + NewLine + NewLine +
            'Download source:' + NewLine + Space + '{#BaseUrl}';
end;

// The SHA256SUMS line for the payload: "<64 hex>  Nexus-Setup.exe". Tolerates
// the "*name" and "./name" spellings other tools emit. '' when absent.
function ExpectedPayloadHash(const SumsFile: String): String;
var
  Lines: TArrayOfString;
  I: Integer;
  Line, Name: String;
begin
  Result := '';
  if not LoadStringsFromFile(SumsFile, Lines) then
    Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if (Length(Line) > 65) and (Line[65] = ' ') then
    begin
      Name := Trim(Copy(Line, 66, Length(Line)));
      if Copy(Name, 1, 1) = '*' then
        Delete(Name, 1, 1);
      if Copy(Name, 1, 2) = './' then
        Delete(Name, 1, 2);
      if CompareText(Name, '{#PayloadName}') = 0 then
      begin
        Result := Lowercase(Copy(Line, 1, 64));
        Exit;
      end;
    end;
  end;
end;

// Install click: fetch the checksum list first so the payload download can
// be pinned to its published hash (the download page rejects a mismatch).
function NextButtonClick(CurPageID: Integer): Boolean;
var
  Hash: String;
  InPayload, Downloaded: Boolean;
begin
  Result := True;
  InPayload := False;
  Downloaded := False;
  if CurPageID <> wpReady then
    Exit;
  DownloadPage.Clear;
  DownloadPage.Add('{#SumsUrl}', '{#SumsName}', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      Hash := ExpectedPayloadHash(ExpandConstant('{tmp}\{#SumsName}'));
      if Hash = '' then
        RaiseException('The release checksum list has no entry for {#PayloadName}.');
      DownloadPage.Clear;
      DownloadPage.Add('{#PayloadUrl}', '{#PayloadName}', Hash);
      InPayload := True;
      DownloadPage.Download;
      Downloaded := True;
      // Real-time scanners can remove the file the moment it lands.
      if not FileExists(ExpandConstant('{tmp}\{#PayloadName}')) then
        RaiseException('{#PayloadName} is missing after download.');
    except
      if DownloadPage.AbortedByUser then
        Log('Download aborted by user.')
      else if InPayload and (Downloaded or not IsTransferError(GetExceptionMessage)) then
      begin
        Log('Payload blocked during or after download: ' + GetExceptionMessage);
        ShowAntivirusBlock;
      end
      else
        SuppressibleMsgBox(AddPeriod(GetExceptionMessage), mbCriticalError, MB_OK, IDOK);
      Result := False;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

// The payload's own "open dashboard" step is skipped under /SILENT, so do it
// here, from the user's session, at the location it installed to.
procedure OpenDashboard();
var
  Dir: String;
  ResultCode: Integer;
begin
  if not RegQueryStringValue(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#PayloadAppId}_is1', 'InstallLocation', Dir) then
    Dir := ExpandConstant('{commonpf64}\Nexus');
  Exec(AddBackslash(Dir) + 'Nexus.exe', '--open-app', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

// Runs the verified payload. ShellExec (not CreateProcess) so its
// requireAdministrator manifest elevates it; waiting keeps {tmp} alive until
// it finishes. Done from [Code] rather than [Run] so a payload that fails, or
// a declined UAC prompt, fails this Setup too: exit code 3, versus 1 for a
// download or hash failure (a scripted "Nexus-Installer.exe /VERYSILENT" must
// not report success with nothing installed). This wizard is the only one
// the user sees: an interactive run drives the payload with /SILENT (a
// progress window, its default directory) plus /DESKTOPICON=1, since a silent
// payload creates no desktop icon unless asked (Nexus.iss DesktopIconChecked;
// payloads older than that switch ignore it), a silent stub run (/SILENT or /VERYSILENT; the script cannot tell them
// apart) drives it very silently. The stub's own window stays up, disabled,
// behind the payload's progress: hiding it first would forfeit foreground
// activation for the process it launches.
procedure CurStepChanged(CurStep: TSetupStep);
var
  PayloadPath: String;
  Params: String;
  ResultCode: Integer;
begin
  if CurStep <> ssInstall then
    Exit;
  PayloadPath := ExpandConstant('{tmp}\{#PayloadName}');
  if not PayloadSignatureTrusted(PayloadPath) then
  begin
    Log('Aborting install: {#PayloadName} failed digital signature verification.');
    if not WizardSilent then
      SuppressibleMsgBox('{#PayloadName} failed digital signature verification.', mbCriticalError, MB_OK, IDOK);
    Abort;
  end;
  if WizardSilent then
    Params := '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
  else
    Params := '/SILENT /DESKTOPICON=1';
  if not ShellExec('', PayloadPath, Params, '', SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode) then
  begin
    // 1223 = the user declined the UAC prompt: as deliberate as a cancel.
    if ResultCode = 1223 then
      Abort;
    // 5 = access denied, 225/226 = virus or unwanted software detected, 2/3 =
    // file or path gone: all mean the scanner took the payload.
    if (ResultCode = 5) or (ResultCode = 225) or (ResultCode = 226) or
       (((ResultCode = 2) or (ResultCode = 3)) and not FileExists(ExpandConstant('{tmp}\{#PayloadName}'))) then
    begin
      Log('Payload blocked, ShellExec error ' + IntToStr(ResultCode));
      // Abort, not RaiseException: a raise pops a blocking error box even
      // under /VERYSILENT. Both paths end as a failed run, like a declined UAC.
      ShowAntivirusBlock;
      Abort;
    end;
    RaiseException(Format('Could not start {#PayloadName} (error %d).', [ResultCode]));
  end;
  Log(Format('{#PayloadName} exited with code %d', [ResultCode]));
  // Inno exit codes 2 and 5 are the user cancelling the payload's wizard: end
  // quietly (still a non-zero exit), no error box for a deliberate cancel.
  if (ResultCode = 2) or (ResultCode = 5) then
    Abort;
  if ResultCode <> 0 then
    RaiseException(Format('{#PayloadName} exited with code %d.', [ResultCode]));
  if not WizardSilent then
    OpenDashboard;
end;
