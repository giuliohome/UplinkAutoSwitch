namespace UplinkAutoSwitch.App

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal

/// One thing that is wrong with the permissions of a file or folder.
type Finding = { Path: string; Problem: string }

/// File-system permissions, with the approach of DnsAutoSwitch (its Security.fs).
/// The service runs as LocalSystem: whoever can change its executable, its libraries, its
/// configuration, or the folder it writes its log to, can run code as SYSTEM. All of those must
/// be writable by SYSTEM, Administrators and TrustedInstaller only, and so must every parent
/// folder (renaming a parent swaps everything below it).
/// The audit functions only read permissions (check, install, start of the service); the others
/// change them (install only).
module Security =
    let private systemSid = SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
    let private administratorsSid = SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)

    let private trustedInstallerSid =
        SecurityIdentifier "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"

    /// OWNER RIGHTS: an entry for whoever owns the object. The owner is checked on its own.
    let private ownerRightsSid = SecurityIdentifier "S-1-3-4"

    /// The accounts that may change what the service runs.
    let isTrusted (sid: SecurityIdentifier) : bool =
        sid = systemSid || sid = administratorsSid || sid = trustedInstallerSid

    // Access mask bits (winnt.h). On a folder, writeData means "add a file" and appendData
    // "add a subfolder".
    let private writeData = 0x2
    let private appendData = 0x4
    let private writeExtendedAttributes = 0x10
    let private deleteChild = 0x40
    let private delete = 0x10000
    let private writeDac = 0x40000
    let private writeOwner = 0x80000
    let private genericAll = 0x10000000
    let private genericWrite = 0x40000000

    /// On a file the service runs, reads or writes: change it, delete it, or change who may.
    let fileMask: int =
        writeData
        ||| appendData
        ||| writeExtendedAttributes
        ||| delete
        ||| writeDac
        ||| writeOwner
        ||| genericAll
        ||| genericWrite

    /// On a folder holding such files: the same, plus deleting any child. Adding a file counts
    /// too: a DLL planted next to the executable runs as SYSTEM.
    let folderMask: int = fileMask ||| deleteChild

    /// On a parent folder: renaming or deleting it swaps everything below. Adding entries to it
    /// is harmless.
    let parentMask: int = deleteChild ||| delete ||| writeDac ||| writeOwner ||| genericAll

    let private rightNames =
        [ writeData, "write or add files"
          appendData, "append or add folders"
          writeExtendedAttributes, "write extended attributes"
          deleteChild, "delete children"
          delete, "delete or rename"
          writeDac, "change permissions"
          writeOwner, "take ownership"
          genericAll, "full control"
          genericWrite, "write" ]

    let private describe (rights: int) : string =
        rightNames
        |> List.filter (fun (bit, _) -> (rights &&& bit) <> 0)
        |> List.map snd
        |> String.concat ", "

    /// "DESKTOP\alice" for a SID, or the SID itself when no name is found for it.
    let accountName (sid: SecurityIdentifier) : string =
        try
            (sid.Translate typeof<NTAccount>).Value
        with _ ->
            sid.Value

    /// Problems in one security descriptor: an owner other than SYSTEM, Administrators or
    /// TrustedInstaller (an owner can always rewrite the permissions), or an allow entry giving
    /// anybody else one of the rights in mask. Inherit-only entries are skipped: they apply to
    /// the children, which are checked on their own.
    let problems (mask: int) (security: FileSystemSecurity) : string list =
        let ownerProblem =
            match security.GetOwner typeof<SecurityIdentifier> with
            | :? SecurityIdentifier as owner when isTrusted owner -> []
            | :? SecurityIdentifier as owner ->
                [ sprintf "owned by %s, who can change its permissions" (accountName owner) ]
            | _ -> [ "has no owner" ]

        let entryProblems =
            security.GetAccessRules(true, true, typeof<SecurityIdentifier>)
            |> Seq.cast<FileSystemAccessRule>
            |> Seq.choose (fun rule ->
                let sid = rule.IdentityReference :?> SecurityIdentifier
                let granted = int rule.FileSystemRights &&& mask

                let applies =
                    rule.AccessControlType = AccessControlType.Allow
                    && not (rule.PropagationFlags.HasFlag PropagationFlags.InheritOnly)

                if applies && granted <> 0 && not (isTrusted sid) && sid <> ownerRightsSid then
                    Some(sprintf "%s can %s" (accountName sid) (describe granted))
                else
                    None)
            |> List.ofSeq

        ownerProblem @ entryProblems

    let private isLink (info: FileSystemInfo) : bool =
        info.Attributes.HasFlag FileAttributes.ReparsePoint

    let private readSecurity (info: FileSystemInfo) : FileSystemSecurity =
        let sections = AccessControlSections.Owner ||| AccessControlSections.Access

        match info with
        | :? DirectoryInfo as directory ->
            FileSystemAclExtensions.GetAccessControl(directory, sections) :> FileSystemSecurity
        | :? FileInfo as file -> FileSystemAclExtensions.GetAccessControl(file, sections) :> FileSystemSecurity
        | _ -> invalidArg (nameof info) "file or folder expected"

    /// One file or folder. A link (reparse point) is reported, never followed.
    let private inspect (mask: int) (info: FileSystemInfo) : Finding list =
        let finding (problem: string) =
            { Path = info.FullName
              Problem = problem }

        try
            if not info.Exists then
                [ finding "does not exist" ]
            elif isLink info then
                [ finding "is a link (reparse point)" ]
            else
                problems mask (readSecurity info) |> List.map finding
        with ex ->
            [ finding (sprintf "permissions not readable (%s)" ex.Message) ]

    /// The parent folders of a path, nearest first, up to the drive root.
    let parents (path: string) : string list =
        let rec up (current: string) : string list =
            match Path.GetDirectoryName current with
            | null
            | "" -> []
            | parent -> parent :: up parent

        up (Path.TrimEndingDirectorySeparator(Path.GetFullPath path))

    /// The parent folders of folder: an ordinary user must not be able to rename or delete any
    /// of them.
    let auditParents (folder: string) : Finding list =
        parents folder
        |> List.collect (fun parent -> inspect parentMask (DirectoryInfo parent))

    /// Every file and folder below folder. Links are reported, not followed.
    let rec private auditTree (folder: DirectoryInfo) : Finding list =
        let listing =
            try
                Ok(folder.GetFileSystemInfos())
            with ex ->
                Error ex.Message

        match listing with
        | Error message ->
            [ { Path = folder.FullName
                Problem = sprintf "not readable (%s)" message } ]
        | Ok entries ->
            entries
            |> List.ofArray
            |> List.collect (fun entry ->
                match entry with
                | :? DirectoryInfo as directory when not (isLink directory) ->
                    inspect folderMask directory @ auditTree directory
                | _ -> inspect fileMask entry)

    /// The install folder (executable, libraries, configuration), everything below it, and its
    /// parent folders.
    let auditInstall (folder: string) : Finding list =
        let root = DirectoryInfo(Path.GetFullPath folder)
        let below = if root.Exists && not (isLink root) then auditTree root else []
        inspect folderMask root @ auditParents root.FullName @ below

    /// The log folder, its parents and the log files. The service writes and rotates the log as
    /// SYSTEM: a user who can plant a link there makes SYSTEM overwrite any file.
    let auditLog (logFile: string) : Finding list =
        try
            let full = Path.GetFullPath logFile
            let folder = DirectoryInfo(Path.GetDirectoryName full)

            if not folder.Exists then
                [ { Path = folder.FullName
                    Problem = "does not exist (install creates the default log folder)" } ]
            else
                let files =
                    [ full; full + ".1" ]
                    |> List.choose (fun path ->
                        let file = FileInfo path
                        let directory = DirectoryInfo path

                        if file.Exists then Some(file :> FileSystemInfo)
                        elif directory.Exists then Some(directory :> FileSystemInfo)
                        else None)

                inspect folderMask folder
                @ auditParents folder.FullName
                @ List.collect (inspect fileMask) files
        with ex ->
            [ { Path = logFile
                Problem = sprintf "not checkable (%s)" ex.Message } ]

    /// A finding on one line.
    let text (finding: Finding) : string =
        sprintf "%s: %s" finding.Path finding.Problem

    /// At most max findings as text lines, plus how many were left out.
    let summarize (max: int) (findings: Finding list) : string list =
        [ for finding in List.truncate max findings do
              yield text finding

          if findings.Length > max then
              yield sprintf "... and %d more" (findings.Length - max) ]

    // Permissions install applies, as SDDL. O:BA = owner Administrators. D:PAI = protected list:
    // nothing is inherited from the parent. (A;OICI;FA;;;SY) = allow, inherited by files and
    // subfolders, full access, SYSTEM. BA = Administrators, BU = Users.
    // 0x1200a9 = read and execute.

    /// Install folder and log folder: SYSTEM and Administrators full control, Users read and
    /// execute. Unlike DnsAutoSwitch there is no folder where users may create files: every
    /// command goes through the pipe.
    [<Literal>]
    let LockedSddl = "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)"

    /// Everything below a locked folder: owner Administrators, no entries of its own, everything
    /// inherited.
    [<Literal>]
    let InheritSddl = "O:BAD:AI"

    /// Replaces the owner and the permission list of one file or folder.
    let applySddl (sddl: string) (info: FileSystemInfo) : unit =
        let sections = AccessControlSections.Owner ||| AccessControlSections.Access

        match info with
        | :? DirectoryInfo as directory ->
            let security = DirectorySecurity()
            security.SetSecurityDescriptorSddlForm(sddl, sections)
            FileSystemAclExtensions.SetAccessControl(directory, security)
        | :? FileInfo as file ->
            let security = FileSecurity()
            security.SetSecurityDescriptorSddlForm(sddl, sections)
            FileSystemAclExtensions.SetAccessControl(file, security)
        | _ -> invalidArg (nameof info) "file or folder expected"

    /// Links (reparse points) at or below a folder, without following any.
    let rec private linksIn (directory: DirectoryInfo) : string list =
        if isLink directory then
            [ directory.FullName ]
        else
            directory.GetFileSystemInfos()
            |> List.ofArray
            |> List.collect (fun entry ->
                match entry with
                | :? DirectoryInfo as child -> linksIn child
                | _ when isLink entry -> [ entry.FullName ]
                | _ -> [])

    /// Changing the permissions of a folder propagates them to everything below it, so a link
    /// there is refused before anything is changed: whatever it points to must not get these
    /// permissions.
    let private refuseLinks (directory: DirectoryInfo) : Result<unit, string> =
        match linksIn directory with
        | [] -> Ok()
        | link :: _ -> Error(sprintf "%s is a link (reparse point): remove it, then run install again" link)

    /// Locks a folder tree: folderSddl on the folder, childSddl on everything below. The folder
    /// goes first, so nobody can add entries while the children are being reset. Links are
    /// refused, never followed. CHANGES PERMISSIONS.
    let lockTree (folderSddl: string) (childSddl: string) (folder: string) : Result<unit, string> =
        let rec reset (directory: DirectoryInfo) : unit =
            for entry in directory.GetFileSystemInfos() do
                // Checked again: one could have appeared before the folder was locked.
                if isLink entry then
                    failwithf "%s is a link (reparse point): remove it, then run install again" entry.FullName

                applySddl childSddl entry

                match entry with
                | :? DirectoryInfo as child -> reset child
                | _ -> ()

        try
            let root = DirectoryInfo(Path.GetFullPath folder)

            refuseLinks root
            |> Result.map (fun () ->
                applySddl folderSddl root
                reset root)
        with ex ->
            Error ex.Message

    /// Creates a folder with the given permissions, or applies them to an existing one. The
    /// folder must end up a plain folder owned by SYSTEM, Administrators or TrustedInstaller:
    /// one an ordinary user created (even in the moment between the check and the creation)
    /// could hide links, so it is refused rather than taken over. CHANGES PERMISSIONS.
    let prepareFolder (sddl: string) (folder: string) : Result<unit, string> =
        try
            let directory = DirectoryInfo(Path.GetFullPath folder)

            if not directory.Exists && not (File.Exists directory.FullName) then
                let security = DirectorySecurity()

                security.SetSecurityDescriptorSddlForm(
                    sddl,
                    AccessControlSections.Owner ||| AccessControlSections.Access
                )

                // Created with its permissions in one call: it never has the parent's, not even
                // for a moment.
                FileSystemAclExtensions.Create(directory, security)
                directory.Refresh()

            if File.Exists directory.FullName then
                Error(sprintf "%s is a file: delete it, then run install again" directory.FullName)
            elif isLink directory then
                Error(sprintf "%s is a link (reparse point): remove it, then run install again" directory.FullName)
            else
                match (readSecurity directory).GetOwner typeof<SecurityIdentifier> with
                | :? SecurityIdentifier as owner when isTrusted owner ->
                    refuseLinks directory |> Result.map (fun () -> applySddl sddl directory)
                | :? SecurityIdentifier as owner ->
                    Error(
                        sprintf
                            "%s belongs to %s: delete it, then run install again"
                            directory.FullName
                            (accountName owner)
                    )
                | _ -> Error(sprintf "%s has no owner: delete it, then run install again" directory.FullName)
        with ex ->
            Error ex.Message
