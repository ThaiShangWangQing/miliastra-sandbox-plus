using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

internal static class EditorLifetime
{
    private static volatile Process? connectedEditor;
    internal static Process? ConnectedEditor => connectedEditor;
    internal static bool RequestClose()
    {
        try { return connectedEditor?.CloseMainWindow()==true; }
        catch(InvalidOperationException) { return false; }
    }
    // The launcher identifies the connected WPF worker. Its bootstrap process can exit earlier.
    internal static async Task FollowAsync(CancellationTokenSource shutdown)
    {
        Process? editor = null;
        Task? exit = null;
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream($"NativeSession.Editor.{Environment.ProcessId}",
                    PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(shutdown.Token);
                using var reader = new StreamReader(pipe, Encoding.ASCII, false, 128, true);
                using var writer = new StreamWriter(pipe, Encoding.ASCII, 128, true) { AutoFlush = true };
                try
                {
                    var parts = (await reader.ReadLineAsync(shutdown.Token))?.Split(' ');
                    if (parts is not [var pid, var ticks] || !int.TryParse(pid, out int processId) ||
                        !long.TryParse(ticks, CultureInfo.InvariantCulture, out long started))
                    {
                        await writer.WriteLineAsync("Invalid editor identity");
                        continue;
                    }
                    if (editor != null && editor.Id != processId)
                    {
                        await writer.WriteLineAsync("Editor identity changed");
                        continue;
                    }
                    if (editor == null)
                    {
                        editor = Process.GetProcessById(processId);
                        try
                        {
                            _ = editor.Handle;
                            if (editor.StartTime.ToUniversalTime().Ticks != started)
                                throw new InvalidOperationException("Editor creation time changed");
                        }
                        catch
                        {
                            editor.Dispose();
                            editor = null;
                            throw;
                        }
                        connectedEditor=editor;
                        exit = StopOnExitAsync(editor, shutdown);
                    }
                    await writer.WriteLineAsync("OK");
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Console.Error.WriteLine($"Editor lifetime: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            if (exit != null) await exit;
            connectedEditor=null;
            editor?.Dispose();
        }
    }

    private static async Task StopOnExitAsync(Process editor, CancellationTokenSource shutdown)
    {
        await editor.WaitForExitAsync();
        try
        {
            // Only this worker owned the editor connection. The bootstrap process can exit much earlier.
            Console.Error.WriteLine($"WPF worker pid={editor.Id} exit={editor.ExitCode} (0x{editor.ExitCode:X8})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
        finally { shutdown.Cancel(); }
    }
}
