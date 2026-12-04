using System;
using System.Collections.Generic;
using System.Linq;

namespace RobinHood.Services;

public class GuideItemEntry
{
    public string Category { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AccentColorHex { get; set; } = "#1A9FFF";
}

public static class GuideContentService
{
    public static List<GuideItemEntry> GetItems(string langCode, string categoryKey, string? searchQuery = null)
    {
        bool isFa = string.Equals(langCode, "fa", StringComparison.OrdinalIgnoreCase);
        var all = isFa ? BuildPersianGuide() : BuildEnglishGuide();

        string q = searchQuery?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(q))
        {
            return all.Where(x =>
                x.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Badge.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (string.IsNullOrWhiteSpace(categoryKey) || categoryKey.Equals("All", StringComparison.OrdinalIgnoreCase))
            return all;

        return all.Where(x => x.Category.Equals(categoryKey, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static List<GuideItemEntry> BuildEnglishGuide() => new()
    {
        // HOME
        new() { Category = "Home", Badge = "HOME", AccentColorHex = "#1A9FFF", Title = "Choose Game Folder — 1-Click Auto-Patch",
            Description = "Pick or drag any Steam game folder here. Robin Hood scans local files for the Steam AppID, auto-fetches from Steam if missing, asks you with a Skip option if offline, patches Experimental + Overlay, and opens the game in Library." },
        new() { Category = "Home", Badge = "PING", AccentColorHex = "#59BF40", Title = "Internet Ping — 8.8.8.8",
            Description = "Measures live network latency every 3 seconds against 8.8.8.8 using ICMP with automatic TCP fallback so you can see connection stability at a glance." },
        new() { Category = "Home", Badge = "NETWORK", AccentColorHex = "#66C0F4", Title = "LAN & VPN Network Card",
            Description = "Automatically highlights your active Radmin VPN, ZeroTier, Hamachi, Tailscale, or local Wi-Fi/Ethernet IP address for quick multiplayer sharing." },
        new() { Category = "Home", Badge = "LIBRARY", AccentColorHex = "#59BF40", Title = "Library Status Card",
            Description = "Shows how many games you are managing and how many of them are already patched, so you can see the state of your whole library at a glance." },

        // LIBRARY
        new() { Category = "Library", Badge = "PLAY", AccentColorHex = "#59BF40", Title = "PLAY & Launch Arguments / Run as Admin",
            Description = "Starts the game directly or via ColdClientLoader. You can enter optional command-line flags like -dx11 or -windowed and enable Run as Administrator; both auto-save per game." },
        new() { Category = "Library", Badge = "PATCH", AccentColorHex = "#1A9FFF", Title = "SMART PATCH",
            Description = "Safely backs up original steam_api DLLs to *.robinhood.backup, deploys the built-in GBE Fork engine, scans interfaces, and writes all steam_settings config files." },
        new() { Category = "Library", Badge = "MODE", AccentColorHex = "#66C0F4", Title = "Patch Mode — Experimental, Regular, ColdClient",
            Description = "Experimental + Overlay enables Shift+Tab overlay and invites. Regular Stable skips the overlay for maximum stability. ColdClientLoader injects via loader without modifying original game DLLs." },
        new() { Category = "Library", Badge = "STEAM", AccentColorHex = "#66C0F4", Title = "Steam AppID & Fetch",
            Description = "Identifies the game for saves, DLCs, achievements, and LAN lobbies. Click Fetch to automatically pull AppID, cover art, DLC list, and supported languages from Steam." },
        new() { Category = "Library", Badge = "TARGET", AccentColorHex = "#E5A93C", Title = "EXE Picker, Open Folder & Undo All",
            Description = "Use EXE to manually pick the game binary if auto-detection chooses a launcher. Folder opens Windows Explorer. Undo All completely restores original files and removes every file added by Robin Hood." },
        new() { Category = "Library", Badge = "SHELF", AccentColorHex = "#1A9FFF", Title = "All Games, Scan Folder & Update All",
            Description = "Click Scan to auto-import all Steam games inside a parent directory. Update All re-applies the built-in GBE Fork engine to every patched game while keeping your configs and original backups intact." },

        // LAN
        new() { Category = "Lan", Badge = "VPN", AccentColorHex = "#59BF40", Title = "Active IP, Adapter Switcher & Copy IP",
            Description = "Detects Radmin VPN, ZeroTier, Hamachi, and local adapters automatically. Copy your IP with one click and send it to friends so they can add you to their peer list." },
        new() { Category = "Lan", Badge = "LOBBY", AccentColorHex = "#59BF40", Title = "Launch Lobby Connect",
            Description = "Opens the built-in GBE Fork lobby_connect utility so you can see active multiplayer lobbies hosted by friends on LAN or Radmin VPN and join directly." },
        new() { Category = "Lan", Badge = "PEERS", AccentColorHex = "#1A9FFF", Title = "Connected Peers & Live Friend Ping",
            Description = "Add friend IPs like 26.x.x.x into custom_broadcasts.txt. Robin Hood automatically pings every listed friend every few seconds so you know immediately if the VPN tunnel is reachable." },
        new() { Category = "Lan", Badge = "RULES", AccentColorHex = "#66C0F4", Title = "LAN & Invite Switches",
            Description = "Allow External Internet & VPN is required for Radmin/ZeroTier. Auto-Accept Invites accepts game invites automatically without Shift+Tab. Share Leaderboards syncs scores on LAN. LAN Listen Port must match across all friends." },

        // ADVANCED
        new() { Category = "Advanced", Badge = "CORE", AccentColorHex = "#1A9FFF", Title = "Core & Tickets",
            Description = "Modern Auth Ticket and Embed GC Token improve compatibility with newer games. Record Playtime tracks hours played. Steam Hardware Type lets you emulate a PC, Steam Deck, or Steam Machine." },
        new() { Category = "Advanced", Badge = "DLC", AccentColorHex = "#59BF40", Title = "DLC & Controller",
            Description = "Unlock All DLCs reports every DLC as owned. Use Resolve to fetch real DLC names from Steam. Force Enable SteamInput and Controller Type let you pick Xbox, PlayStation, or Switch button prompts." },
        new() { Category = "Advanced", Badge = "ACH", AccentColorHex = "#E5A93C", Title = "Achievements & Stats",
            Description = "Generate JSON downloads achievement definitions and icons into steam_settings so unlock popups work offline. You can also import existing achievements.json or stats.json files." },
        new() { Category = "Advanced", Badge = "LOADER", AccentColorHex = "#66C0F4", Title = "ColdClient, Extra DLLs & Workshop Mods",
            Description = "Fine-tune ColdClientLoader injection, Stub DRM unpacker, legacy Steam.dll, persistence mode, Extra DLLs, Depots, App Paths, and local Workshop mod folders." },
        new() { Category = "Advanced", Badge = "HUD", AccentColorHex = "#1A9FFF", Title = "Overlay, HUD, Custom Font & Sounds",
            Description = "Toggle Shift+Tab overlay, live FPS, frametime, playtime, screenshot F12 key, hook delay seconds, toast position, color, size, corner rounding, custom TTF font, and custom WAV notification sounds." },
        new() { Category = "Advanced", Badge = "SAVES", AccentColorHex = "#59BF40", Title = "Saves, Playtime & INI Preview",
            Description = "Inspect exact save folders, check playtime and unlocked achievements, back up saves as a ZIP archive, and preview the exact generated INI output live." },

        // SUPPORT
        new() { Category = "Support", Badge = "HEALTH", AccentColorHex = "#59BF40", Title = "Live Health Diagnostics",
            Description = "Automatically inspects the selected game for overlay DLLs, Windows Steam registry keys, conflicting OnlineFix/Unsteam files, and Epic EOS emulator status." },
        new() { Category = "Support", Badge = "FIX #1", AccentColorHex = "#1A9FFF", Title = "Steam Overlay Error 126 Fix",
            Description = "Deploys the Experimental steam_api DLL, lightweight steamclient stub, and GameOverlayRenderer DLLs, and sets a safe hook delay so Shift+Tab works cleanly." },
        new() { Category = "Support", Badge = "FIX #2", AccentColorHex = "#1A9FFF", Title = "RegQueryValueExW Error 2 Fix",
            Description = "Initializes missing HKCU Steam registry keys without overwriting a real Steam install, fixing startup crashes in games that query Steam paths." },
        new() { Category = "Support", Badge = "FIX #3 & #4", AccentColorHex = "#1A9FFF", Title = "OnlineFix Interface & EOS_Connect Fix",
            Description = "Safely archives conflicting OnlineFix files and deploys the built-in Nemirtingas Epic Emulator directly from inside RobinHood.exe with your persistent EpicId." },
        new() { Category = "Support", Badge = "FIX #5", AccentColorHex = "#E5A93C", Title = "Unsteam / OnlineFix Conflict Cleaner",
            Description = "Scans filenames and internal DLL signatures to archive conflicting Unsteam or OnlineFix proxy DLLs into reversible backups." },

        // PROFILE & SETTINGS
        new() { Category = "Settings", Badge = "PROFILE", AccentColorHex = "#57CBDE", Title = "Player Profile — Top-Right Username Pill",
            Description = "Click your username in the top-right bar to set your nickname, unique SteamID64, avatar image, game language, IP country, and portable vs global save folder paths. Everything auto-saves." },
        new() { Category = "Settings", Badge = "STYLE", AccentColorHex = "#66C0F4", Title = "Themes, Wallpapers & 3 App Icons",
            Description = "Pick from 8 Steam themes, 4 built-in wallpapers or any custom image with 5% to 90% opacity, and switch between Forest Green, Shadow Dark, or Crimson Red app icons across the app and Windows shortcuts." },
        new() { Category = "Settings", Badge = "UPDATE", AccentColorHex = "#59BF40", Title = "Updates & App Backup",
            Description = "Check GitHub for new Robin Hood versions with strict SHA-256 checksum verification before install, and export or restore your entire library and settings as a portable ZIP backup." },
    };

    private static List<GuideItemEntry> BuildPersianGuide() => new()
    {
        // HOME
        new() { Category = "Home", Badge = "خانه", AccentColorHex = "#1A9FFF", Title = "دکمه Choose Game Folder — پچ سریع تک‌کلیکی",
            Description = "پوشه بازی را انتخاب یا روی صفحه رها کنید. برنامه اول داخل فایل‌های بازی دنبال Steam AppID می‌گردد، اگر نبود آنلاین از استیم می‌گیرد، اگر باز هم پیدا نشد پنجره ورود AppID با گزینه اسکیپ باز می‌شود و در نهایت بازی با حالت Experimental + Overlay پچ شده و در کتابخانه باز می‌شود." },
        new() { Category = "Home", Badge = "پینگ", AccentColorHex = "#59BF40", Title = "کارت پینگ اینترنت — 8.8.8.8",
            Description = "هر ۳ ثانیه پینگ واقعی اینترنت را از 8.8.8.8 می‌گیرد و در صورت بسته بودن ICMP به‌صورت خودکار با TCP چک می‌کند تا پایداری اتصال همیشه جلوی چشم باشد." },
        new() { Category = "Home", Badge = "شبکه", AccentColorHex = "#66C0F4", Title = "کارت شبکه LAN و VPN",
            Description = "به‌صورت خودکار آی‌پی فعال Radmin VPN، ZeroTier، Hamachi یا شبکه محلی شما را تشخیص داده و نمایش می‌دهد." },
        new() { Category = "Home", Badge = "کتابخانه", AccentColorHex = "#59BF40", Title = "کارت وضعیت کتابخانه",
            Description = "تعداد کل بازی‌هایی که مدیریت می‌کنید و تعداد بازی‌های پچ‌شده را نشان می‌دهد تا وضعیت کل کتابخانه در یک نگاه مشخص باشد." },

        // LIBRARY
        new() { Category = "Library", Badge = "اجرا", AccentColorHex = "#59BF40", Title = "دکمه PLAY، آرگومان اجرا و دسترسی ادمین",
            Description = "بازی را مستقیم یا از طریق ColdClientLoader اجرا می‌کند. در نوار زیر آن می‌توانید پارامترهای اجرا مثل -dx11 یا -windowed را وارد کنید و گزینه Run as Administrator را بزنید؛ همه خودکار ذخیره می‌شوند." },
        new() { Category = "Library", Badge = "پچ", AccentColorHex = "#1A9FFF", Title = "دکمه SMART PATCH",
            Description = "از فایل‌های اصلی steam_api بازی بکاپ امن می‌گیرد، فایل‌های موتور داخلی GBE Fork را جایگزین می‌کند، اینترفیس‌ها را استخراج کرده و کل فایل‌های تنظیمات steam_settings را می‌سازد." },
        new() { Category = "Library", Badge = "حالت پچ", AccentColorHex = "#66C0F4", Title = "حالت‌های پچ — Experimental، Regular و ColdClient",
            Description = "حالت Experimental + Overlay منوی Shift+Tab و دعوت دوستان را فعال می‌کند. حالت Regular بدون اورلی و بسیار پایدار است. حالت ColdClientLoader بدون دستکاری DLLهای اصلی بازی را از طریق لودر اجرا می‌کند." },
        new() { Category = "Library", Badge = "استیم", AccentColorHex = "#66C0F4", Title = "شناسه Steam AppID و دکمه Fetch",
            Description = "شناسه عددی بازی در استیم است که برای سیو، DLC، اچیومنت و لابی LAN لازم است. با زدن Fetch نام بازی، کاور، DLCها و زبان‌ها خودکار از استیم دریافت می‌شوند." },
        new() { Category = "Library", Badge = "کنترل", AccentColorHex = "#E5A93C", Title = "انتخاب EXE، باز کردن پوشه و بازگردانی کامل Undo",
            Description = "با EXE می‌توانید فایل اجرایی اصلی بازی را دستی مشخص کنید. دکمه پوشه مسیر بازی را باز می‌کند. دکمه قرمز Undo تمام تغییرات Robin Hood را پاک کرده و فایل‌های اصلی بازی را کاملاً برمی‌گرداند." },
        new() { Category = "Library", Badge = "کتابخانه", AccentColorHex = "#1A9FFF", Title = "همه بازی‌ها، اسکن پوشه و آپدیت همه",
            Description = "با دکمه ذره‌بین می‌توانید کل پوشه بازی‌های سیستم را یک‌جا اسکن کنید. دکمه Update All موتور داخلی را روی تمام بازی‌های پچ‌شده بدون پاک شدن تنظیمات دوباره اعمال می‌کند." },

        // LAN
        new() { Category = "Lan", Badge = "VPN", AccentColorHex = "#59BF40", Title = "آی‌پی فعال، انتخاب کارت شبکه و کپی IP",
            Description = "کارت شبکه Radmin VPN، ZeroTier، Hamachi و وای‌فای را خودکار پیدا می‌کند. با یک کلیک آی‌پی خود را کپی کنید و برای دوستانتان بفرستید." },
        new() { Category = "Lan", Badge = "لابی", AccentColorHex = "#59BF40", Title = "دکمه Launch Lobby Connect",
            Description = "ابزار داخلی lobby_connect موتور GBE Fork را باز می‌کند تا لابی‌های بازی دوستانتان در LAN یا Radmin VPN را ببینید و مستقیم وارد شوید." },
        new() { Category = "Lan", Badge = "دوستان", AccentColorHex = "#1A9FFF", Title = "لیست آی‌پی دوستان و پینگ زنده",
            Description = "آی‌پی دوستانتان مثل 26.x.x.x را اضافه کنید تا در custom_broadcasts.txt ذخیره شود. برنامه هر چند ثانیه از هر دوست پینگ زنده می‌گیرد تا مطمئن شوید اتصال VPN برقرار است." },
        new() { Category = "Lan", Badge = "قوانین", AccentColorHex = "#66C0F4", Title = "تنظیمات چندنفره و دعوت‌نامه",
            Description = "گزینه Allow External Internet & VPN برای بازی روی Radmin و ZeroTier ضروری است. گزینه Auto-Accept دعوت دوستان را بدون نیاز به Shift+Tab قبول می‌کند. عدد LAN Listen Port باید بین همه دوستان یکسان باشد." },

        // ADVANCED
        new() { Category = "Advanced", Badge = "هسته", AccentColorHex = "#1A9FFF", Title = "تنظیمات هسته و تیکت — Core & Tickets",
            Description = "تیکت مدرن و GC Token سازگاری با بازی‌های جدید را بالا می‌برند. Record Playtime زمان بازی را ثبت می‌کند و Hardware Type اجازه می‌دهد بازی را به شکل PC یا Steam Deck اجرا کنید." },
        new() { Category = "Advanced", Badge = "DLC", AccentColorHex = "#59BF40", Title = "مدیریت DLC و دسته بازی",
            Description = "گزینه Unlock All DLCs تمام بسته‌های الحاقی را باز می‌کند و دکمه Resolve اسم واقعی آن‌ها را از استیم می‌گیرد. نوع دسته بازی را می‌توانید بین Xbox، PlayStation و Switch انتخاب کنید." },
        new() { Category = "Advanced", Badge = "اچیومنت", AccentColorHex = "#E5A93C", Title = "اچیومنت‌ها و آمار بازی",
            Description = "دکمه Generate JSON فایل achievements.json و آیکون‌ها را از استیم می‌سازد تا هنگام باز شدن اچیومنت در بازی نوتیفیکیشن نمایش داده شود." },
        new() { Category = "Advanced", Badge = "لودر", AccentColorHex = "#66C0F4", Title = "تنظیمات ColdClient، DLL اضافه و مادهای Workshop",
            Description = "کنترل تزریق steamclient و اورلی، آنپکر Stub DRM، فایل قدیمی Steam.dll، حالت ماندگاری لودر، افزودن DLLهای ماد و ساخت پوشه مادهای Steam Workshop." },
        new() { Category = "Advanced", Badge = "اورلی", AccentColorHex = "#1A9FFF", Title = "اورلی، نمایشگر FPS، فونت و صداها",
            Description = "فعال کردن Shift+Tab، نمایش زنده FPS و Frametime، کلید اسکرین‌شات F12، تأخیر Hook برای جلوگیری از کرش، رنگ و اندازه نوتیفیکیشن، فونت دلخواه و صدای WAV اختصاصی." },
        new() { Category = "Advanced", Badge = "سیو", AccentColorHex = "#59BF40", Title = "سیوها، زمان بازی و پیش‌نمایش INI",
            Description = "دسترسی سریع به پوشه سیو بازی و سیو عمومی، گرفتن بکاپ ZIP از سیوها، دیدن درصد اچیومنت‌ها و مشاهده زنده خروجی دقیق فایل‌های INI." },

        // SUPPORT
        new() { Category = "Support", Badge = "سلامت", AccentColorHex = "#59BF40", Title = "بررسی سلامت زنده بازی",
            Description = "وضعیت فایل‌های اورلی، کلیدهای رجیستری استیم، فایل‌های متداخل OnlineFix یا Unsteam و وضعیت شبیه‌ساز Epic EOS را به‌صورت زنده بررسی و نمایش می‌دهد." },
        new() { Category = "Support", Badge = "فیکس ۱", AccentColorHex = "#1A9FFF", Title = "رفع خطای 126 اورلی استیم",
            Description = "فایل Experimental، استاب سبک steamclient و GameOverlayRenderer را نصب و تنظیم می‌کند تا مشکل ارور 126 و باز نشدن Shift+Tab حل شود." },
        new() { Category = "Support", Badge = "فیکس ۲", AccentColorHex = "#1A9FFF", Title = "رفع خطای RegQueryValueExW Error 2",
            Description = "کلیدهای خالی رجیستری استیم در HKCU را بدون آسیب به استیم اصلی مقداردهی می‌کند تا بازی‌هایی که مسیر استیم را چک می‌کنند کرش نکنند." },
        new() { Category = "Support", Badge = "فیکس ۳ و ۴", AccentColorHex = "#1A9FFF", Title = "رفع خطای OnlineFix Interface و EOS_Connect",
            Description = "فایل‌های متداخل OnlineFix را بکاپ گرفته و شبیه‌ساز داخلی Nemirtingas Epic Emulator را مستقیم از داخل خود برنامه همراه با EpicId ثابت اعمال می‌کند." },
        new() { Category = "Support", Badge = "فیکس ۵", AccentColorHex = "#E5A93C", Title = "پاک‌سازی تداخل Unsteam و OnlineFix",
            Description = "نام فایل‌ها و امضای داخلی DLLها را اسکن کرده و فایل‌های متداخل کرک‌های قبلی را به‌صورت ایمن و قابل بازگشت بکاپ می‌گیرد." },

        // PROFILE & SETTINGS
        new() { Category = "Settings", Badge = "پروفایل", AccentColorHex = "#57CBDE", Title = "پروفایل بازیکن — کلیک روی نام کاربری بالا",
            Description = "با کلیک روی نام کاربری در گوشه بالا-راست می‌توانید اسم درون‌بازی، SteamID64 یکتا، عکس آواتار، زبان بازی، کشور و مسیر سیوها را تنظیم کنید. همه تغییرات خودکار ذخیره می‌شوند." },
        new() { Category = "Settings", Badge = "ظاهر", AccentColorHex = "#66C0F4", Title = "تم‌ها، پس‌زمینه تا ۹۰٪ و ۳ آیکون برنامه",
            Description = "از بین ۸ تم استیمی، ۴ عکس پس‌زمینه داخلی یا عکس دلخواه با تنظیم شفافیت تا ۹۰ درصد، و ۳ آیکون سبز جنگلی، مشکی سایه و قرمز یاقوتی انتخاب کنید." },
        new() { Category = "Settings", Badge = "آپدیت", AccentColorHex = "#59BF40", Title = "آپدیت خودکار با SHA-256 و بکاپ تنظیمات",
            Description = "آخرین نسخه Robin Hood را از گیتهاب بررسی و پس از راستی‌آزمایی SHA-256 نصب کنید، یا از کل لیست بازی‌ها و تنظیمات یک بکاپ ZIP بگیرید و روی ویندوز جدید بازیابی کنید." },
    };
}
