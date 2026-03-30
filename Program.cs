using System;
using System.IO;
using System.Linq;
using System.Threading;
using HidSharp;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

class Program
{
    const int RECONNECT_DELAY_MS = 3000;
    const int POLL_DELAY_MS = 4;

    static readonly string ConfigPath = Path.Combine(
        AppContext.BaseDirectory, "device.cfg");

    static int VID;
    static int PID;

    static void Main(string[] args)
    {
        Console.WriteLine("=== FENDER STRAT PS4 → XBOX 360 MAPPER ===");
        Console.WriteLine("[*] Press Ctrl+C to exit.\n");

        bool forceSelect = args.Contains("--select");

        if (!forceSelect && LoadConfig())
        {
            Console.WriteLine($"[+] Saved device loaded: VID={VID:X4} PID={PID:X4}");
            Console.WriteLine("[*] Run with --select to choose a different device.\n");
        }
        else
        {
            if (!SelectDevice())
            {
                Console.WriteLine("[!] No device selected. Exiting.");
                return;
            }
        }

        while (true)
        {
            try
            {
                RunMapper();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[!] Critical error: {ex.Message}");
                Console.WriteLine($"[*] Restarting in {RECONNECT_DELAY_MS / 1000}s...");
                Thread.Sleep(RECONNECT_DELAY_MS);
            }
        }
    }

    // ── DEVICE SELECTION ─────────────────────────────────────────────────

    static bool SelectDevice()
    {
        Console.WriteLine("[*] Scanning for HID devices...\n");

        var devices = DeviceList.Local
            .GetHidDevices()
            .GroupBy(d => (d.VendorID, d.ProductID))
            .Select(g => g.First())
            .OrderBy(d => d.VendorID)
            .ThenBy(d => d.ProductID)
            .ToList();

        if (devices.Count == 0)
        {
            Console.WriteLine("[!] No HID devices found. Make sure your device is connected.");
            return false;
        }

        Console.WriteLine($"{"#",-4} {"VID",-8} {"PID",-8} {"Name"}");
        Console.WriteLine(new string('─', 60));

        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            string name;
            try { name = d.GetProductName(); }
            catch { name = "(unknown)"; }

            Console.WriteLine($"{i + 1,-4} 0x{d.VendorID:X4}   0x{d.ProductID:X4}   {name}");
        }

        Console.WriteLine();
        Console.Write($"Select a device [1-{devices.Count}]: ");
        string input = Console.ReadLine();

        if (!int.TryParse(input, out int choice) || choice < 1 || choice > devices.Count)
        {
            Console.WriteLine("[!] Invalid selection.");
            return false;
        }

        var selected = devices[choice - 1];
        VID = selected.VendorID;
        PID = selected.ProductID;

        string selectedName;
        try { selectedName = selected.GetProductName(); }
        catch { selectedName = "(unknown)"; }

        Console.WriteLine($"\n[+] Selected: {selectedName} (VID=0x{VID:X4} PID=0x{PID:X4})");

        SaveConfig();
        return true;
    }

    // ── CONFIG PERSISTENCE ───────────────────────────────────────────────

    static bool LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return false;

            var lines = File.ReadAllLines(ConfigPath);
            foreach (var line in lines)
            {
                var parts = line.Split('=', 2);
                if (parts.Length != 2) continue;
                string key = parts[0].Trim();
                string value = parts[1].Trim();

                if (key == "VID") VID = Convert.ToInt32(value, 16);
                else if (key == "PID") PID = Convert.ToInt32(value, 16);
            }

            return VID != 0 && PID != 0;
        }
        catch
        {
            return false;
        }
    }

    static void SaveConfig()
    {
        try
        {
            File.WriteAllText(ConfigPath, $"VID=0x{VID:X4}\nPID=0x{PID:X4}\n");
            Console.WriteLine($"[+] Device saved to {ConfigPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[!] Could not save config: {ex.Message}");
        }
    }

    // ── MAPPER ───────────────────────────────────────────────────────────

    static void RunMapper()
    {
        HidDevice guitar = WaitForGuitar();

        Console.WriteLine("[*] Initializing virtual Xbox 360 controller...");
        using var client = new ViGEmClient();
        var xbox = client.CreateXbox360Controller();
        xbox.FeedbackReceived += (sender, e) => { };
        xbox.Connect();
        Console.WriteLine("[+] Virtual Xbox 360 controller connected.\n");

        var options = new OpenConfiguration();
        options.SetOption(OpenOption.Exclusive, false);

        if (!guitar.TryOpen(options, out HidStream stream))
        {
            Console.WriteLine("[!] Could not open HID stream.");
            xbox.Disconnect();
            Thread.Sleep(RECONNECT_DELAY_MS);
            return;
        }

        int reportLength = guitar.GetMaxInputReportLength();
        Console.WriteLine($"[+] Stream opened. Report length: {reportLength} bytes.");
        Console.WriteLine("[🎸] Reading guitar input...");

        using (stream)
        {
            stream.ReadTimeout = 3000;
            byte[] report = new byte[reportLength];
            int consecutiveErrors = 0;
            const int MAX_CONSECUTIVE_ERRORS = 10;

            while (true)
            {
                try
                {
                    int bytesRead = stream.Read(report);

                    if (bytesRead > 0)
                    {
                        consecutiveErrors = 0;
                        ProcessReport(report, bytesRead, xbox);
                        xbox.SubmitReport();
                    }

                    Thread.Sleep(POLL_DELAY_MS);
                }
                catch (TimeoutException)
                {
                    consecutiveErrors = 0;
                    Thread.Sleep(POLL_DELAY_MS);
                    continue;
                }
                catch (Exception ex)
                {
                    consecutiveErrors++;
                    Console.WriteLine($"[!] Read error ({consecutiveErrors}/{MAX_CONSECUTIVE_ERRORS}): {ex.Message}");

                    if (consecutiveErrors >= MAX_CONSECUTIVE_ERRORS)
                    {
                        Console.WriteLine("[!] Too many errors. Guitar likely disconnected.");
                        break;
                    }

                    Thread.Sleep(consecutiveErrors * 100);
                }
            }
        }

        xbox.Disconnect();
        Console.WriteLine("[*] Virtual controller disconnected. Waiting for reconnection...\n");
        Thread.Sleep(RECONNECT_DELAY_MS);
    }

    static HidDevice WaitForGuitar()
    {
        HidDevice guitar = null;
        bool firstTry = true;

        while (guitar == null)
        {
            try
            {
                guitar = DeviceList.Local
                    .GetHidDevices()
                    .Where(d => d.VendorID == VID && d.ProductID == PID)
                    .FirstOrDefault(d =>
                    {
                        try { return d.GetMaxInputReportLength() > 0; }
                        catch { return false; }
                    });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[!] Device enumeration error: {ex.Message}");
            }

            if (guitar == null)
            {
                if (firstTry)
                {
                    Console.WriteLine($"[*] Waiting for guitar (VID=0x{VID:X4} PID=0x{PID:X4})...");
                    firstTry = false;
                }
                Thread.Sleep(1000);
            }
        }

        try { Console.WriteLine($"[+] Guitar detected: {guitar.GetProductName()}"); }
        catch { Console.WriteLine("[+] Guitar detected."); }

        Thread.Sleep(500);
        return guitar;
    }

    // ── INPUT PROCESSING ─────────────────────────────────────────────────

    static void ProcessReport(byte[] r, int len, IXbox360Controller xbox)
    {
        // ── FRETS ────────────────────────────────────────────────────────
        bool green      = (r[5] & 0x20) != 0;
        bool red        = (r[5] & 0x40) != 0;
        bool yellow     = (r[5] & 0x80) != 0;
        bool blue       = (r[5] & 0x10) != 0;
        bool orange = (len > 46 && (r[46] & 0x10) != 0) || (len > 47 && (r[47] & 0x10) != 0);


        xbox.SetButtonState(Xbox360Button.A,             green);
        xbox.SetButtonState(Xbox360Button.B,             red);
        xbox.SetButtonState(Xbox360Button.Y,             yellow);
        xbox.SetButtonState(Xbox360Button.X,             blue);
        xbox.SetButtonState(Xbox360Button.LeftShoulder,  orange);

        // ── STRUM BAR + D-PAD ────────────────────────────────────────────
        byte hat = (byte)(r[5] & 0x0F);
        xbox.SetButtonState(Xbox360Button.Up,    hat == 3 || hat == 4 || hat == 5);
        xbox.SetButtonState(Xbox360Button.Down,  hat == 7 || hat == 0 || hat == 1);
        xbox.SetButtonState(Xbox360Button.Left,  hat == 5 || hat == 6 || hat == 7);
        xbox.SetButtonState(Xbox360Button.Right, hat == 1 || hat == 2 || hat == 3);

        // ── WHAMMY BAR ───────────────────────────────────────────────────
        if (len > 44)
        {
            short whammy = (short)(r[44] * 128); // 0→0, 255→32640
            xbox.SetAxisValue(Xbox360Axis.RightThumbY, whammy);
        }

        // ── MENU BUTTONS ─────────────────────────────────────────────────
        xbox.SetButtonState(Xbox360Button.Start, (r[6] & 0x20) != 0);
        xbox.SetButtonState(Xbox360Button.Back,  (r[6] & 0x10) != 0);
        if (len > 6)
            xbox.SetButtonState(Xbox360Button.Guide, (r[6] & 0x01) != 0);
    }
}