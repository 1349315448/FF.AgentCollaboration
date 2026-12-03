using System.Runtime.InteropServices;

namespace FF.AgentCollaboration.Engines;

internal sealed class WindowsPlatformInput : IDisposable
{
    private const uint ProcessedInput = 0x0001;
    private const uint VirtualTerminalInput = 0x0200;
    private readonly nint input = GetStdHandle(-10);
    private readonly uint previousMode;
    private readonly char[] buffer = new char[256];
    private int offset, count;

    internal WindowsPlatformInput()
    {
        // ReadConsoleInput (used by Console.ReadKey) decodes away the paste markers.
        // ReadConsoleW with VT input preserves them and keeps Unicode intact.
        if (!GetConsoleMode(input,out previousMode) || !SetConsoleMode(input,ProcessedInput | VirtualTerminalInput))
            throw ConsoleError("无法启用平台终端的 VT 输入");
    }

    internal bool Available => offset<count || WaitForSingleObject(input,0)==0;

    internal ConsoleKeyInfo Read()
    {
        if (offset == count)
        {
            offset=0;
            if (!ReadConsoleW(input,buffer,buffer.Length,out count,0) || count==0)
                throw ConsoleError("无法读取平台终端输入");
        }
        char value=buffer[offset++];
        ConsoleKey key=value switch
        {
            '\x1b' => ConsoleKey.Escape,
            '\r' or '\n' => ConsoleKey.Enter,
            '\b' or '\x7f' => ConsoleKey.Backspace,
            _ => 0
        };
        return new ConsoleKeyInfo(value,key,false,false,false);
    }

    public void Dispose() => SetConsoleMode(input,previousMode);
    private static IOException ConsoleError(string message) =>
        new(message,new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetConsoleMode(nint handle,out uint mode);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool SetConsoleMode(nint handle,uint mode);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern bool ReadConsoleW(nint handle,[Out] char[] buffer,int length,out int read,nint reserved);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle,uint milliseconds);
}
