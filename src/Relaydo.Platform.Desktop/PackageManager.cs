using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Relaydo.Core;

namespace Relaydo.Platform.Desktop;

public sealed record PackageEntry(SignedPackage Package, string Path, bool Installed);

/// Scans the local catalog without executing it. Installation takes effect on the next launch.
public sealed class PackageManager : IDisposable
{
    private readonly string installed;
    private readonly string state;
    private readonly List<Process> children = new();
    public string Catalog { get; }

    public PackageManager(string profile)
    {
        Catalog = Path.GetFullPath(Path.Combine(profile, "catalog"));
        installed = Path.GetFullPath(Path.Combine(profile, "installed"));
        state = Path.GetFullPath(Path.Combine(profile, "services"));
    }

    private static void Prepare(string path)
    {
        Directory.CreateDirectory(path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected link.");
    }

    public void OpenCatalog()
    {
        Prepare(Catalog);
        using var launcher = Process.Start(new ProcessStartInfo(Catalog) { UseShellExecute = true });
    }

    private static FileStream Open(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unexpected link.");
        return File.OpenRead(path);
    }

    private static SignedPackage Check(Stream stream)
    {
        var package = SignedPackage.Verify(stream);
        if (package.Runtime != RuntimeInformation.RuntimeIdentifier)
            throw new InvalidDataException("Incompatible runtime.");
        return package;
    }

    private string Target(SignedPackage package) => Path.Combine(installed, "plugin-" + package.Id + ".relaydo");

    public PackageEntry[] Scan(bool active, Action<string> rejected)
    {
        var entries = new List<PackageEntry>();
        var directory = active ? installed : Catalog;
        if (!Directory.Exists(directory)) return [];
        try
        {
            Prepare(directory);
            foreach (var file in Directory.EnumerateFiles(directory, "*.relaydo").Take(128))
            {
                try
                {
                    using var stream = Open(file);
                    var package = Check(stream);
                    if (active && Target(package) != file) throw new InvalidDataException();
                    entries.Add(new PackageEntry(package, file, active));
                }
                catch (Exception) { rejected(Path.GetFileName(file)); }
            }
        }
        catch (Exception) { rejected(Path.GetFileName(directory)); }
        return entries.ToArray();
    }

    public void Install(PackageEntry entry, string trustedFingerprint)
    {
        if (entry.Installed || Path.GetDirectoryName(entry.Path) != Catalog) throw new InvalidDataException();
        Prepare(installed);
        using var source = Open(entry.Path);
        var package = Check(source);
        if (package != entry.Package || !package.Publisher.Equals(trustedFingerprint.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Publisher fingerprint or package changed.");
        string destination = Target(package);
        bool updating = File.Exists(destination);
        if (!updating && Directory.EnumerateFiles(installed, "*.relaydo").Take(16).Count() >= 16)
            throw new InvalidOperationException("The profile supports up to 16 managed services.");
        if (updating)
        {
            using var previous = Open(destination);
            var prior = Check(previous);
            if (prior.Id != package.Id || prior.Publisher != package.Publisher || prior.Version >= package.Version)
                throw new InvalidDataException("Update requires the same publisher and a higher version.");
        }
        string temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                source.Position = 0;
                source.CopyTo(output);
                if (Check(output) != package) throw new InvalidDataException();
            }
            File.Move(temporary, destination, updating);
        }
        finally { File.Delete(temporary); }
    }

    public void Uninstall(PackageEntry entry)
    {
        if (!entry.Installed || Path.GetDirectoryName(entry.Path) != installed) throw new InvalidDataException();
        Prepare(installed);
        using (var stream = Open(entry.Path))
            if (Check(stream) != entry.Package || entry.Path != Target(entry.Package)) throw new InvalidDataException();
        File.Delete(entry.Path);
    }

    public string Workspace(PackageEntry entry) =>
        Path.Combine(state, "workspaces", entry.Package.Publisher + "-" + entry.Package.Id);

    private IExtensionAction[] Launch(PackageEntry entry)
    {
        using var package = Open(entry.Path);
        var metadata = Check(package);
        if (metadata != entry.Package) throw new InvalidDataException();
        Prepare(state);
        string directory = Path.Combine(state, metadata.Publisher + "-" + metadata.Digest);
        Prepare(directory);
        string profile = Path.Combine(directory, "profile");
        Prepare(profile);
        string extensionDir = Path.Combine(profile, "extensions");
        Prepare(extensionDir);
        string manifest = Path.Combine(extensionDir, metadata.Id + ".json");
        if (File.Exists(manifest)) File.Delete(manifest);
        string executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "service.exe" : "service");
        string temporary = executable + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                package.CopyTo(output);
                output.Position = 0;
                if (Convert.ToHexString(SHA256.HashData(output)) != metadata.Digest) throw new InvalidDataException();
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.Move(temporary, executable, true);
        }
        finally { File.Delete(temporary); }

        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(profile);
        // Keep host-managed configuration separate from per-build credentials.
        string workspaces = Path.Combine(state, "workspaces");
        Prepare(workspaces);
        string workspace = Workspace(entry);
        Prepare(workspace);
        start.Environment["RELAYDO_WORKSPACE"] = workspace;
        var child = Process.Start(start) ?? throw new IOException();
        try
        {
            var timer = Stopwatch.StartNew();
            while (!File.Exists(manifest) && !child.HasExited && timer.Elapsed < TimeSpan.FromSeconds(8))
                Thread.Sleep(50);
            if (child.HasExited || !File.Exists(manifest)) throw new IOException();
            var actions = DesktopExtensions.ParseManaged(manifest, metadata.Id);
            lock (children) children.Add(child);
            return actions;
        }
        catch
        {
            Stop(child);
            throw;
        }
    }

    public IExtensionAction[] StartServices(Action<string> rejected)
    {
        var result = new List<IExtensionAction>();
        foreach (var entry in Scan(true, rejected).Take(16))
        {
            try { result.AddRange(Launch(entry)); }
            catch (Exception)
            {
                // Older signed Ollama packages queried /tags before registering any actions.
                // Give a concurrently starting daemon one more attempt until the user upgrades.
                if (entry.Package.Id == "local.ollama" &&
                    entry.Package.Publisher == PluginCatalog.Publisher(entry.Package.Id) &&
                    entry.Package.Version < new Version(1, 1, 0))
                {
                    Thread.Sleep(1000);
                    try { result.AddRange(Launch(entry)); continue; }
                    catch (Exception) { }
                }
                rejected(entry.Package.Id);
            }
        }
        return result.ToArray();
    }

    private static void Stop(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(3000);
            }
            if (child.HasExited && child.StartInfo.FileName.Length > 0) File.Delete(child.StartInfo.FileName);
        }
        catch (Exception) { }
        finally { child.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var child in children) Stop(child);
        children.Clear();
    }
}
