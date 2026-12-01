using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace StarCitizen.Crewmate.Windows;

public enum VJoyDriverAction { Enable, Disable }
public sealed record VJoyDriverNode(string InstanceId, bool Disabled);

public static class VJoyDriver
{
    public const string InstallerName = "vJoySetup_v2.2.2.0_Win10_Win11.exe";
    internal const string InstallerHash = "EF569A3105CD301B89580F18F60C66B339E95296ACF2C0DFCAF4B4BBF8AB68FE";

    // Query the PnP manager by service name. This never opens the joystick's device interface.
    public static VJoyDriverNode[] Inspect()
    {
        const uint flags = 0x2 | 0x100 | 0x10000040; // SERVICE | PRESENT | DONOTGENERATE
        while (true)
        {
            Check(CM_Get_Device_ID_List_SizeW(out uint size, "vjoy", flags));
            var buffer = new char[size];
            var result = CM_Get_Device_ID_ListW("vjoy", buffer, size, flags);
            if (result == 0x1a) continue; // Device list grew between calls.
            Check(result);
            List<VJoyDriverNode> nodes = [];
            foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                result = CM_Locate_DevNodeW(out uint node, id, 0);
                if (result == 0x0d) continue; // Removed since enumeration.
                Check(result);
                Check(CM_Get_DevNode_Status(out _, out uint problem, node, 0));
                nodes.Add(new(id, problem == 22)); // CM_PROB_DISABLED
            }
            return [.. nodes];
        }

        static void Check(uint code)
        {
            if (code != 0) throw new InvalidOperationException($"Windows could not read the vJoy device state (CM 0x{code:X}).");
        }
    }

    public static Task<string> ChangeAsync(VJoyDriverAction action) =>
        ChangeAsync(action, Inspect, RunElevatedAsync, AppContext.BaseDirectory);

    internal static async Task<string> ChangeAsync(VJoyDriverAction action, Func<VJoyDriverNode[]> inspect,
        Func<string, string[], Task<int>> run, string appDirectory)
    {
        var nodes = inspect();
        int exit = 0;
        if (nodes.Length == 0 && action == VJoyDriverAction.Enable)
        {
            var path = Path.Combine(appDirectory, "vjoy", InstallerName);
            // Keep the verified file open through launch so it cannot be replaced before elevation.
            using var installer = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(installer)) != InstallerHash)
                throw new InvalidDataException("The bundled vJoy installer failed verification. Extract a fresh Star Citizen Crewmate ZIP.");
            exit = await run(path, ["/NORESTART", "/RESTARTEXITCODE=3010"]);
        }
        else
        {
            var tool = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            bool enable = action == VJoyDriverAction.Enable;
            foreach (var node in nodes.Where(node => node.Disabled == enable))
            {
                exit = await run(tool, [enable ? "/enable-device" : "/disable-device", node.InstanceId]);
                if (exit != 0) break;
            }
        }
        if (exit == 3010) return "Windows requires a restart to finish changing vJoy.";
        if (exit != 0) throw new InvalidOperationException($"vJoy setup or device control ended with exit code {exit}.");
        nodes = inspect();
        if (nodes.Length == 0 && action == VJoyDriverAction.Disable) return "vJoy is not installed.";
        if (nodes.Length == 0 || nodes.Any(n => n.Disabled == (action == VJoyDriverAction.Enable)))
            throw new InvalidOperationException("Windows did not complete the requested vJoy change. Check Device Manager.");
        return action == VJoyDriverAction.Enable ? "vJoy enabled." : "vJoy disabled.";
    }

    private static async Task<int> RunElevatedAsync(string file, string[] arguments)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = true, Verb = "runas" };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new Win32Exception("Could not start device control.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
}
