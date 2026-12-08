using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MessengerLoc.Installer;

internal static unsafe class NativeMethods
{
    public const int IdOk = 1;
    public const int IdCancel = 2;

    public const int TdfEnableHyperlinks = 0x0001;
    public const int TdfUseCommandLinks = 0x0010;
    public const int TdfAllowDialogCancellation = 0x0008;
    public const int TdfPositionRelativeToWindow = 0x1000;

    public static readonly IntPtr TdWarningIcon = new(unchecked((ushort)-1));
    public static readonly IntPtr TdErrorIcon = new(unchecked((ushort)-2));
    public static readonly IntPtr TdInformationIcon = new(unchecked((ushort)-3));
    public static readonly IntPtr TdShieldIcon = new(unchecked((ushort)-4));

    private const uint ClsctxInprocServer = 0x1;
    private const uint StgmWrite = 0x00000001;
    private const uint CoinitApartmentThreaded = 0x2;

    private const int HwndBroadcast = 0xFFFF;
    private const uint WmFontChange = 0x001D;
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    public struct TaskDialogButton
    {
        public int ButtonId;
        public char* ButtonText;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    public struct TaskDialogConfig
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public IntPtr hInstance;
        public uint dwFlags;
        public uint dwCommonButtons;
        public char* pszWindowTitle;
        public IntPtr hMainIcon;
        public char* pszMainInstruction;
        public char* pszContent;
        public uint cButtons;
        public TaskDialogButton* pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public TaskDialogButton* pRadioButtons;
        public int nDefaultRadioButton;
        public char* pszVerificationText;
        public char* pszExpandedInformation;
        public char* pszExpandedControlText;
        public char* pszCollapsedControlText;
        public IntPtr hFooterIcon;
        public char* pszFooter;
        public IntPtr pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern int TaskDialogIndirect(
        TaskDialogConfig* pTaskConfig,
        out int pnButton,
        out int pnRadioButton,
        out int pfVerificationFlagChecked);

    [DllImport("gdi32.dll", EntryPoint = "AddFontResourceW", CharSet = CharSet.Unicode)]
    public static extern int AddFontResource(string lpFilename);

    [DllImport("gdi32.dll", EntryPoint = "RemoveFontResourceW", CharSet = CharSet.Unicode)]
    public static extern int RemoveFontResource(string lpFileName);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        string? lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    public static void BroadcastFontChange()
    {
        SendMessageTimeout(new IntPtr(HwndBroadcast), WmFontChange, UIntPtr.Zero, null, SmtoAbortIfHung, 2000, out _);
    }

    public static void BroadcastEnvironmentChange()
    {
        SendMessageTimeout(new IntPtr(HwndBroadcast), WmSettingChange, UIntPtr.Zero, "Environment", SmtoAbortIfHung, 2000, out _);
    }

    public static (int ButtonId, bool Verified) ShowCommandDialog(
        string windowTitle,
        string mainInstruction,
        string content,
        (int Id, string Text)[] commandButtons,
        string? verificationText = null,
        bool defaultVerified = true,
        IntPtr? icon = null)
    {
        var pinnedStrings = new List<IntPtr>();
        try
        {
            char* AllocStr(string? s)
            {
                if (s is null) return null;
                var ptr = Marshal.StringToHGlobalUni(s);
                pinnedStrings.Add(ptr);
                return (char*)ptr;
            }

            var buttons = stackalloc TaskDialogButton[commandButtons.Length];
            for (var i = 0; i < commandButtons.Length; i++)
            {
                buttons[i] = new TaskDialogButton
                {
                    ButtonId = commandButtons[i].Id,
                    ButtonText = AllocStr(commandButtons[i].Text)
                };
            }

            uint flags = TdfUseCommandLinks | TdfAllowDialogCancellation;
            if (verificationText is not null && defaultVerified)
            {
                flags |= 0x0100; // TDF_VERIFICATION_FLAG_CHECKED
            }

            var cfg = new TaskDialogConfig
            {
                cbSize = (uint)sizeof(TaskDialogConfig),
                dwFlags = flags,
                pszWindowTitle = AllocStr(windowTitle),
                hMainIcon = icon ?? TdInformationIcon,
                pszMainInstruction = AllocStr(mainInstruction),
                pszContent = AllocStr(content),
                cButtons = (uint)commandButtons.Length,
                pButtons = buttons,
                nDefaultButton = commandButtons.Length > 0 ? commandButtons[0].Id : IdOk,
                pszVerificationText = AllocStr(verificationText),
                cxWidth = 230
            };

            var hr = TaskDialogIndirect(&cfg, out var clickedButton, out _, out var verified);
            if (hr < 0)
            {
                return (IdCancel, false);
            }

            return (clickedButton, verified != 0);
        }
        finally
        {
            foreach (var ptr in pinnedStrings)
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }

    public static void ShowMessageDialog(
        string windowTitle,
        string mainInstruction,
        string content,
        IntPtr? icon = null)
    {
        fixed (char* pTitle = windowTitle)
        fixed (char* pMain = mainInstruction)
        fixed (char* pContent = content)
        {
            var cfg = new TaskDialogConfig
            {
                cbSize = (uint)sizeof(TaskDialogConfig),
                dwFlags = TdfAllowDialogCancellation,
                dwCommonButtons = 0x0001, // TDCBF_OK_BUTTON
                pszWindowTitle = pTitle,
                hMainIcon = icon ?? TdInformationIcon,
                pszMainInstruction = pMain,
                pszContent = pContent,
                cxWidth = 220
            };

            TaskDialogIndirect(&cfg, out _, out _, out _);
        }
    }

    public static bool CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string description,
        string iconPath)
    {
        var clsidShellLink = new Guid("00021401-0000-0000-C000-000000000046");
        var iidShellLinkW = new Guid("000214F9-0000-0000-C000-000000000046");
        var iidPersistFile = new Guid("0000010B-0000-0000-C000-000000000046");

        var comHr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
        var didInit = comHr is 0 or 1;
        IntPtr pShellLink = IntPtr.Zero;
        IntPtr pPersistFile = IntPtr.Zero;

        try
        {
            if (CoCreateInstance(clsidShellLink, IntPtr.Zero, ClsctxInprocServer, iidShellLinkW, out pShellLink) < 0 ||
                pShellLink == IntPtr.Zero)
            {
                return false;
            }

            var slVtbl = *(IntPtr**)pShellLink;

            fixed (char* pTarget = targetPath)
            fixed (char* pArgs = arguments)
            fixed (char* pWorkDir = workingDirectory)
            fixed (char* pDesc = description)
            fixed (char* pIcon = iconPath)
            fixed (char* pShortcut = shortcutPath)
            {
                // IShellLinkW slots: 7=SetDescription, 9=SetWorkingDirectory, 11=SetArguments, 17=SetIconLocation, 20=SetPath
                if (((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)slVtbl[20])(pShellLink, pTarget) < 0) return false;
                if (((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)slVtbl[11])(pShellLink, pArgs) < 0) return false;
                if (((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)slVtbl[9])(pShellLink, pWorkDir) < 0) return false;
                if (((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)slVtbl[7])(pShellLink, pDesc) < 0) return false;
                if (((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)slVtbl[17])(pShellLink, pIcon, 0) < 0) return false;

                // IUnknown::QueryInterface (slot 0)
                var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)slVtbl[0];
                if (qi(pShellLink, &iidPersistFile, &pPersistFile) >= 0 && pPersistFile != IntPtr.Zero)
                {
                    var pfVtbl = *(IntPtr**)pPersistFile;
                    // IPersistFile::Save (slot 6)
                    var saveHr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)pfVtbl[6])(pPersistFile, pShortcut, 1);
                    return saveHr >= 0;
                }
            }

            return false;
        }
        finally
        {
            if (pPersistFile != IntPtr.Zero)
            {
                var pfVtbl = *(IntPtr**)pPersistFile;
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)pfVtbl[2])(pPersistFile);
            }

            if (pShellLink != IntPtr.Zero)
            {
                var slVtbl = *(IntPtr**)pShellLink;
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)slVtbl[2])(pShellLink);
            }

            if (didInit)
            {
                CoUninitialize();
            }
        }
    }
}
