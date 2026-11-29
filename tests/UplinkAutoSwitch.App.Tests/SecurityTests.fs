/// Permissions of files and folders: what counts as "ordinary users can change it", and what
/// install does to a folder. In memory with security descriptors copied from Windows 11, and on
/// disk in a folder of the tests, with the account of the tests standing in for Administrators
/// (it can make itself the owner; nothing here needs elevation).
module UplinkAutoSwitch.App.Tests.SecurityTests

open System
open System.Diagnostics
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open Xunit
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private descriptor (sddl: string) : DirectorySecurity =
    let security = DirectorySecurity()
    security.SetSecurityDescriptorSddlForm sddl
    security

/// A local account that is not an administrator. The domain part is made up.
let private someUser = "S-1-5-21-1000-2000-3000-1001"
let private trustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"
let private modify = "0x1301bf"

// ---- in memory -----------------------------------------------------------------------------

[<Fact>]
let ``the permissions install sets have no problems`` () =
    Assert.Empty(Security.problems Security.folderMask (descriptor Security.LockedSddl))
    Assert.Empty(Security.problems Security.fileMask (descriptor Security.LockedSddl))
    Assert.Empty(Security.problems Security.parentMask (descriptor Security.LockedSddl))

[<Fact>]
let ``the permissions install sets: SYSTEM and Administrators full control, Users read and execute, nothing inherited`` () =
    let rules =
        (descriptor Security.LockedSddl).GetAccessRules(true, true, typeof<SecurityIdentifier>)
        |> Seq.cast<FileSystemAccessRule>
        |> Seq.map (fun rule -> rule.IdentityReference.Value, rule.FileSystemRights, rule.IsInherited)
        |> List.ofSeq

    Assert.Equal<(string * FileSystemRights * bool) list>(
        [ "S-1-5-18", FileSystemRights.FullControl, false
          "S-1-5-32-544", FileSystemRights.FullControl, false
          "S-1-5-32-545", FileSystemRights.ReadAndExecute ||| FileSystemRights.Synchronize, false ],
        rules
    )

    Assert.True((descriptor Security.LockedSddl).AreAccessRulesProtected)

[<Fact>]
let ``a folder a user created under C:\ is flagged for its owner and for Authenticated Users`` () =
    let tools =
        sprintf "O:%sD:AI(A;OICIID;FA;;;BA)(A;OICIID;FA;;;SY)(A;OICIID;0x1200a9;;;BU)" someUser
        + sprintf "(A;ID;%s;;;AU)(A;OICIIOID;%s;;;AU)" modify modify

    let found = Security.problems Security.parentMask (descriptor tools)
    // The owner, and Authenticated Users; the inherit-only copy of that entry is not counted twice.
    Assert.Equal(2, found.Length)
    Assert.Contains(found, fun problem -> problem.StartsWith "owned by")
    Assert.Contains(found, fun problem -> problem.Contains "delete or rename")

[<Fact>]
let ``the drive root lets users add folders, which is fine for a parent but not for the install folder`` () =
    let root =
        sprintf "O:%sD:(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)" trustedInstaller
        + sprintf "(A;OICIIO;%s;;;AU)(A;;0x4;;;AU)" modify

    Assert.Empty(Security.problems Security.parentMask (descriptor root))
    Assert.NotEmpty(Security.problems Security.folderMask (descriptor root))

[<Fact>]
let ``Program Files and ProgramData are fine as parents`` () =
    let programFiles =
        sprintf "O:%sD:PAI(A;;FA;;;%s)(A;CIIO;GA;;;%s)" trustedInstaller trustedInstaller trustedInstaller
        + "(A;;0x1301bf;;;SY)(A;OICIIO;GA;;;SY)(A;;0x1301bf;;;BA)(A;OICIIO;GA;;;BA)"
        + "(A;;0x1200a9;;;BU)(A;OICIIO;GXGR;;;BU)(A;OICIIO;GA;;;CO)(A;;0x1200a9;;;AC)(A;OICIIO;GXGR;;;AC)"

    let programData =
        "O:SYD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICIIO;GA;;;CO)(A;OICI;0x1200a9;;;BU)(A;CI;0x116;;;BU)"

    Assert.Empty(Security.problems Security.parentMask (descriptor programFiles))
    Assert.Empty(Security.problems Security.parentMask (descriptor programData))

[<Fact>]
let ``a folder created by an elevated administrator under Program Files is fine as the install folder`` () =
    // What a new folder inherits there; its owner is the Administrators group.
    let created =
        sprintf "O:BAD:AI(A;ID;FA;;;%s)(A;CIIOID;GA;;;%s)" trustedInstaller trustedInstaller
        + "(A;ID;FA;;;SY)(A;OICIIOID;GA;;;SY)(A;ID;FA;;;BA)(A;OICIIOID;GA;;;BA)"
        + "(A;ID;0x1200a9;;;BU)(A;OICIIOID;GXGR;;;BU)(A;OICIIOID;GA;;;CO)(A;ID;0x1200a9;;;AC)(A;OICIIOID;GXGR;;;AC)"

    Assert.Empty(Security.problems Security.folderMask (descriptor created))

[<Fact>]
let ``a folder where users may create files is fine as a parent, not for the log or the executable`` () =
    let writable =
        "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200ab;;;BU)(A;OIIO;FR;;;BU)(A;OIIO;0x1301bf;;;CO)"

    Assert.Empty(Security.problems Security.parentMask (descriptor writable))

    Assert.Contains(
        Security.problems Security.folderMask (descriptor writable),
        fun problem -> problem.Contains "write or add files"
    )

[<Fact>]
let ``a user who owns a folder is flagged even without write entries`` () =
    let owned =
        sprintf "O:%sD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)" someUser

    Assert.Equal<string list>(
        [ sprintf "owned by %s, who can change its permissions" someUser ],
        Security.problems Security.folderMask (descriptor owned)
    )

[<Fact>]
let ``deny entries are ignored, generic full control is flagged`` () =
    Assert.Empty(Security.problems Security.folderMask (descriptor "O:BAD:P(D;;FA;;;BU)(A;;FA;;;SY)"))
    Assert.NotEmpty(Security.problems Security.parentMask (descriptor "O:BAD:P(A;;GA;;;BU)"))

[<Fact>]
let ``parents go up to the drive root, nearest first`` () =
    Assert.Equal<string list>(
        [ @"C:\Program Files"; @"C:\" ],
        Security.parents @"C:\Program Files\UplinkAutoSwitch\"
    )

[<Fact>]
let ``findings are cut to a number of lines, with how many were left out`` () =
    let findings =
        [ for index in 1..5 ->
              { Path = sprintf @"C:\x\%d" index
                Problem = "is a link (reparse point)" } ]

    Assert.Equal<string list>(
        [ @"C:\x\1: is a link (reparse point)"
          @"C:\x\2: is a link (reparse point)"
          "... and 3 more" ],
        Security.summarize 2 findings
    )

    Assert.Equal(5, (Security.summarize 10 findings).Length)

// ---- on disk -------------------------------------------------------------------------------

let private rulesOf (path: string) : FileSystemAccessRule list =
    let security: FileSystemSecurity =
        if Directory.Exists path then
            FileSystemAclExtensions.GetAccessControl(DirectoryInfo path)
        else
            FileSystemAclExtensions.GetAccessControl(FileInfo path)

    security.GetAccessRules(true, true, typeof<SecurityIdentifier>)
    |> Seq.cast<FileSystemAccessRule>
    |> List.ofSeq

let private sddlOf (path: string) : string =
    if Directory.Exists path then
        FileSystemAclExtensions.GetAccessControl(DirectoryInfo path).GetSecurityDescriptorSddlForm AccessControlSections.All
    else
        FileSystemAclExtensions.GetAccessControl(FileInfo path).GetSecurityDescriptorSddlForm AccessControlSections.All

/// The permissions install sets, with the account of the tests as owner (and with full
/// control, so that the tests can clean up).
let private lockedForMe =
    sprintf "O:%sD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;%s)(A;OICI;0x1200a9;;;BU)" Me.sid Me.sid

let private inheritForMe = sprintf "O:%sD:AI" Me.sid

let private expectOk (result: Result<unit, string>) : unit =
    match result with
    | Ok() -> ()
    | Error problem -> failwith problem

[<Fact>]
let ``lockTree leaves only inherited entries below the folder, and none for Everyone`` () =
    use folder = new TestFolder()
    let first = folder.File("a.txt", "a")
    let second = folder.File(Path.Combine("sub", "b.txt"), "b")
    // An explicit entry that must go: Everyone may write b.txt.
    Security.applySddl (sprintf "O:%sD:(A;;FA;;;WD)" Me.sid) (FileInfo second)
    expectOk (Security.lockTree lockedForMe inheritForMe folder.Path)
    let everyone = SecurityIdentifier(WellKnownSidType.WorldSid, null)

    for path in [ first; Path.GetDirectoryName second; second ] do
        let rules = rulesOf path
        Assert.NotEmpty rules

        for rule in rules do
            Assert.True(rule.IsInherited, sprintf "%s: explicit entry for %O" path rule.IdentityReference)

        Assert.DoesNotContain(rules, fun rule -> rule.IdentityReference = everyone)

    let users = SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)

    for rule in rulesOf second |> List.filter (fun rule -> rule.IdentityReference = users) do
        Assert.Equal(FileSystemRights.ReadAndExecute ||| FileSystemRights.Synchronize, rule.FileSystemRights)

[<Fact>]
let ``lockTree refuses a link inside the folder and does not touch what it points to`` () =
    use folder = new TestFolder()
    use target = new TestFolder()
    let outside = target.File("outside.txt", "x")
    let before = sddlOf outside
    let link = Path.Combine(folder.Path, "link")
    // A junction needs no privilege, unlike a symbolic link.
    let mklink = ProcessStartInfo("cmd.exe", UseShellExecute = false, CreateNoWindow = true)

    for argument in [ "/c"; "mklink"; "/J"; link; target.Path ] do
        mklink.ArgumentList.Add argument

    use command = Process.Start mklink

    if not (command.WaitForExit 30000) then
        command.Kill true
        failwith "mklink did not end"

    Assert.True(Directory.Exists link, "junction not created")
    let rootBefore = sddlOf folder.Path

    match Security.lockTree lockedForMe inheritForMe folder.Path with
    | Ok() -> failwith "a folder with a link in it was locked"
    | Error problem -> Assert.Contains("is a link (reparse point)", problem)

    // Refused before changing anything, the folder itself included.
    Assert.Equal(rootBefore, sddlOf folder.Path)
    Assert.Equal(before, sddlOf outside)

    Assert.Contains(
        Security.auditInstall folder.Path,
        fun finding -> finding.Path = link && finding.Problem.Contains "link"
    )

[<Fact>]
let ``prepareFolder creates the folder with its permissions, then refuses it if an ordinary user owns it`` () =
    use folder = new TestFolder()
    let path = Path.Combine(folder.Path, "UplinkAutoSwitch")
    let sddl = Security.LockedSddl.Replace("O:BA", sprintf "O:%s" Me.sid)
    let result = Security.prepareFolder sddl path
    // Created, with exactly the requested entries (nothing inherited from the folder above).
    // Creating a folder does not set the "auto-inherited" flag, which says nothing about the entries.
    let entries (security: DirectorySecurity) : string =
        security.GetSecurityDescriptorSddlForm(AccessControlSections.Access).Replace("D:PAI", "D:P")

    Assert.True(Directory.Exists path)
    Assert.Equal(entries (descriptor sddl), entries (FileSystemAclExtensions.GetAccessControl(DirectoryInfo path)))

    // ...but refused, since its owner (the account of the tests, standing in for
    // Administrators) is not one install trusts.
    if not Me.isElevated then
        match result with
        | Ok() -> failwith "a folder owned by an ordinary user was accepted"
        | Error problem -> Assert.Contains("delete it, then run install again", problem)

[<Fact>]
let ``prepareFolder refuses a file where the folder should be`` () =
    use folder = new TestFolder()
    let path = folder.File("UplinkAutoSwitch", "not a folder")

    match Security.prepareFolder Security.LockedSddl path with
    | Ok() -> failwith "a file was accepted as the folder"
    | Error problem -> Assert.Contains("is a file: delete it, then run install again", problem)

[<Fact>]
let ``a folder of an ordinary user is reported by the audit of the install folder, with what is in it`` () =
    if not Me.isElevated then
        use folder = new TestFolder()
        let file = folder.File("UplinkAutoSwitch.exe", "x")
        let found = Security.auditInstall folder.Path
        Assert.Contains(found, fun finding -> finding.Path = folder.Path && finding.Problem.StartsWith "owned by")
        Assert.Contains(found, fun finding -> finding.Path = file && finding.Problem.StartsWith "owned by")

[<Fact>]
let ``auditLog reports a missing log folder`` () =
    use folder = new TestFolder()
    let found = Security.auditLog (Path.Combine(folder.Path, "missing", "UplinkAutoSwitch.log"))
    let finding = Assert.Single found
    Assert.Equal(Path.Combine(folder.Path, "missing"), finding.Path)
    Assert.StartsWith("does not exist", finding.Problem)

[<Fact>]
let ``auditLog looks at the log file and at its archive`` () =
    if not Me.isElevated then
        use folder = new TestFolder()
        let log = folder.File("UplinkAutoSwitch.log", "x")
        let archive = folder.File("UplinkAutoSwitch.log.1", "x")
        let found = Security.auditLog log
        Assert.Contains(found, fun finding -> finding.Path = log)
        Assert.Contains(found, fun finding -> finding.Path = archive)
        Assert.Contains(found, fun finding -> finding.Path = folder.Path)
