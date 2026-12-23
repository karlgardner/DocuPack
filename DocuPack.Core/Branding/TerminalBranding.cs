using System;
using System.IO;
using System.Text;

namespace DocuPack.Core.Branding;

public static class TerminalBrand
{
    public static void Initialize(
        string appName = "DocuPack",
        string version = "1.0.0",
        string subtitle = "In-Process AI Document Library Engine")
    {
        // 1. Set terminal window title and ensure Unicode/UTF-8 symbols render properly
        try
        {
            Console.Title = $"{appName} — v{version}";
        }
        catch
        {
            // Gracefully ignore environments lacking window title capabilities
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Safe fallback when output encoding cannot be changed
        }

        // 2. Clear clutter only when an interactive console is attached
        if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
        {
            try
            {
                Console.Clear();
            }
            catch (IOException)
            {
                // Ignore when running without an interactive console handle
            }
        }

        // 3. Print stylized DocuPack ASCII banner
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(@"
    ____                       ____             __  
   / __ \____  _______  __  __/ __ \____ ______/ /__
  / / / / __ \/ ___/ / / / / / /_/ / __ `/ ___/ //_/
 / /_/ / /_/ / /__/ /_/ / /_/ ____/ /_/ / /__/ ,<   
/_____/\____/\___/\__,_/\__,_/_/    \__,_/\___/_/|_|  
");

        // 4. Accent divider and metadata line
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(new string('─', 64));

        Console.ForegroundColor = ConsoleColor.White;
        Console.Write($"  {appName} ");

        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write($"[v{version}] ");

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.Write("• ");

        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.WriteLine(subtitle);

        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(new string('─', 64));
        Console.ResetColor();
        Console.WriteLine();
    }

    public static void LogStatus(
        string label,
        string message,
        ConsoleColor labelColor = ConsoleColor.Cyan)
    {
        Console.ForegroundColor = labelColor;
        Console.Write($"[{label}] ");
        Console.ResetColor();
        Console.WriteLine(message);
    }
}