using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.StartScreen;

namespace AppGroup
{
    public class Program
    {
        public static NativeMethods.POINT InitialClickPos;
        public static string? InitialStableGroupId { get; private set; }

        [STAThread]
        static void Main(string[] args)
        {
            NativeMethods.GetCursorPos(out InitialClickPos);
            string[] cmdArgs = Environment.GetCommandLineArgs();
            bool isSilent = HasSilentFlag(cmdArgs);

            GroupActivation? activation = null;
            try
            {
                var root = JsonConfigHelper.ReadCurrentRoot();
                if (!isSilent && args.Length > 0) activation = GroupActivation.Parse(root, args);
            }
            catch (Exception ex)
            {
                ShowActivationError($"Could not open AppGroup. Check appgroups.json and its backup.\n\n{ex.Message}");
                return;
            }

            if (cmdArgs.Length <= 1 && !isSilent)
            {
                IntPtr existingMainHWnd = NativeMethods.FindWindow(null, "App Group");
                if (existingMainHWnd != IntPtr.Zero)
                {
                    NativeMethods.SendString(existingMainHWnd, "__SHOW_MAIN__");
                    return;
                }
            }

            if (activation is not null)
            {
                string stableId = activation.Id;
                InitialStableGroupId = stableId;
                InitializeJumpListSync(stableId);
                if (activation.Action == GroupAction.Edit)
                {
                    InitialEditId = stableId;
                    if (EditGroupHelper.Activate(stableId)) return;
                }
                else if (activation.Action == GroupAction.LaunchAll)
                {
                    JsonConfigHelper.LaunchAll(stableId).GetAwaiter().GetResult();
                    return;
                }
                else
                {
                    IntPtr popup = NativeMethods.FindWindow(null, "Popup Window");
                    if (popup != IntPtr.Zero)
                    {
                        NativeMethods.SendString(popup, stableId);
                        NativeMethods.ForceForegroundWindow(popup);
                        return;
                    }
                }
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                DispatcherQueueSynchronizationContext context = new(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }

        internal static string? InitialEditId { get; private set; }

        private static void InitializeJumpListSync(string stableGroupId)
        {
            try
            {
                Task.Run(() => InitializeJumpListAsync(stableGroupId)).Wait();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Sync jump list initialization failed: {ex.Message}");
            }
        }

        private static async Task InitializeJumpListAsync(string stableGroupId)
        {
            try
            {
                JumpList jumpList = await JumpList.LoadCurrentAsync();
                jumpList.Items.Clear();
                jumpList.Items.Add(JumpListItem.CreateWithArguments(
                    JsonConfigHelper.BuildEditActivationArguments(stableGroupId),
                    "Edit this Group"));
                jumpList.Items.Add(JumpListItem.CreateWithArguments(
                    JsonConfigHelper.BuildLaunchAllArguments(stableGroupId),
                    "Launch All"));
                await jumpList.SaveAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Jump list initialization failed: {ex.Message}");
            }
        }

        private static bool HasSilentFlag(string[] args)
        {
            return args.Length == 2 && string.Equals(args[1], "--silent", StringComparison.OrdinalIgnoreCase);
        }

        private static void ShowActivationError(string message)
        {
            Debug.WriteLine(message);
            MessageBox(IntPtr.Zero, message, "AppGroup", 0x00000030u);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
    }
}
