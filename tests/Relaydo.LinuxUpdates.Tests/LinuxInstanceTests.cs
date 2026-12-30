using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Relaydo.Platform.Desktop.Linux;
using Xunit;

namespace Relaydo.LinuxUpdates.Tests;

[SupportedOSPlatform("linux")]
public sealed class LinuxInstanceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("relaydo-instance-");
    public void Dispose() => _root.Delete(true);

    [LinuxFact]
    public void LaunchersUsingAliasesShareOneProfileAndEarlyActivationsAreRemembered()
    {
        var profile = Path.Combine(_root.FullName, "Пользователь " + new string('a', 130));
        using var owner = Assert.IsType<LinuxInstance>(LinuxInstance.Acquire(profile));
        var alias = Path.Combine(_root.FullName, "alias");
        Directory.CreateSymbolicLink(alias, profile);
        Assert.Null(LinuxInstance.Acquire(alias));
        Assert.Null(LinuxInstance.Acquire(Path.Combine(profile, ".")));
        int raised = 0;
        owner.SetActivationHandler(() => Interlocked.Increment(ref raised));
        Assert.Equal(1, Volatile.Read(ref raised));
        Assert.Null(LinuxInstance.Acquire(profile));
        Assert.Equal(2, Volatile.Read(ref raised));
        Assert.Empty(Directory.GetFileSystemEntries(profile));
    }

    [LinuxFact]
    public void SeparateProfilesActivateIndependentlyAndClosingAllowsImmediateRestart()
    {
        var firstPath = Path.Combine(_root.FullName, "one");
        var secondPath = Path.Combine(_root.FullName, "One");
        using var first = Assert.IsType<LinuxInstance>(LinuxInstance.Acquire(firstPath));
        using var second = Assert.IsType<LinuxInstance>(LinuxInstance.Acquire(secondPath));
        int a = 0, b = 0;
        first.SetActivationHandler(() => Interlocked.Increment(ref a));
        second.SetActivationHandler(() => Interlocked.Increment(ref b));
        Assert.Null(LinuxInstance.Acquire(secondPath));
        Assert.Equal(0, Volatile.Read(ref a));
        Assert.Equal(1, Volatile.Read(ref b));
        first.Dispose();
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.SetActivationHandler(() => { }));
        using var restarted = Assert.IsType<LinuxInstance>(LinuxInstance.Acquire(firstPath));
        Assert.Null(LinuxInstance.Acquire(firstPath));
        restarted.SetActivationHandler(() => Interlocked.Increment(ref a));
        Assert.Equal(1, Volatile.Read(ref a));
        Assert.Equal(1, Volatile.Read(ref b));
    }

    [LinuxFact]
    public async Task ConcurrentLaunchesElectExactlyOneOwner()
    {
        using var start = new ManualResetEventSlim();
        var launches = Enumerable.Range(0, 12).Select(_ => Task.Factory.StartNew(() =>
        {
            start.Wait();
            return LinuxInstance.Acquire(_root.FullName);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        start.Set();
        var instances = await Task.WhenAll(launches).WaitAsync(TimeSpan.FromSeconds(8));
        using var owner = Assert.Single(instances.OfType<LinuxInstance>());
        int raised = 0;
        owner.SetActivationHandler(() => Interlocked.Increment(ref raised));
        Assert.Equal(1, Volatile.Read(ref raised));
    }

    [LinuxFact]
    public async Task OwnerExitingBeforeAcknowledgementDoesNotStrandProfile()
    {
        using var old = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        uint uid = geteuid();
        old.Bind(LinuxInstance.Address(_root.FullName, uid));
        old.Listen(1);
        var launch = Task.Run(() => LinuxInstance.Acquire(_root.FullName));
        using var client = await old.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(LinuxInstance.OwnedBy(client, uid));
        Assert.False(LinuxInstance.OwnedBy(client, uid ^ 1));
        old.Dispose();
        client.Dispose();
        using var owner = Assert.IsType<LinuxInstance>(await launch.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(LinuxInstance.Acquire(_root.FullName));
    }

    [DllImport("libc")] private static extern uint geteuid();
}
