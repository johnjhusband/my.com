// Single-instance support: a per-user, per-session named pipe lets a second launch ask the running instance to show its window.
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MyDot;

/// <summary>Pipe server owned by the running instance; invokes the show callback when another launch asks it to activate. Dispose to stop listening.</summary>
internal sealed class SingleInstanceActivation : IDisposable
{
    /// <summary>Pipe name derived from the edition, the Windows user and the session id.</summary>
    internal static string PipeName
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            return $"{Edition.Current.PipePrefix}.{user.User!.Value}.{process.SessionId}";
        }
    }
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task listener;

    /// <summary>Starts listening immediately on <paramref name="pipeName"/> (default <see cref="PipeName"/>); <paramref name="show"/> is called on a background thread.</summary>
    public SingleInstanceActivation(Action show, string? pipeName = null)
    {
        listener = ListenAsync(pipeName ?? PipeName, show);
    }

    private async Task ListenAsync(string pipeName, Action show)
    {
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                await server.WriteAsync(BitConverter.GetBytes(Environment.ProcessId), deadline.Token).ConfigureAwait(false);
                var request = new byte[1];
                await server.ReadExactlyAsync(request, deadline.Token).ConfigureAwait(false);
                if (request[0] != 1) continue;
                show();
                await server.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    /// <summary>Asks an already-running instance to show itself (allowing it to take the foreground). Returns true if it confirmed within 5 seconds; false when none answered.</summary>
    public static async Task<bool> ShowExistingAsync(string? pipeName = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var process = new byte[sizeof(int)];
            await client.ReadExactlyAsync(process, deadline.Token).ConfigureAwait(false);
            AllowSetForegroundWindow((uint)BitConverter.ToInt32(process));
            await client.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            var reply = new byte[1];
            await client.ReadExactlyAsync(reply, deadline.Token).ConfigureAwait(false);
            return reply[0] == 1;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Stops the listener and waits for it to finish.</summary>
    public void Dispose()
    {
        lifetime.Cancel();
        listener.GetAwaiter().GetResult();
        lifetime.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
