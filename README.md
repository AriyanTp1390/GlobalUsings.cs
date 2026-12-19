# CPU Cleaner (+ GAMING MODE)

Windows 10/11 · C# · .NET 8 · WPF · رابط فارسی RTL، تم تیره (آبی) و Gaming (قرمز)

## ساخت EXE
1. نصب .NET 8 SDK
2. اجرای `build.bat` (یا دستور dotnet publish داخل آن)
3. خروجی: `publish\CPUCleaner.exe` (تک‌فایل، Self-contained، بدون نیاز به نصب .NET)

بدون ویندوز: workflow آماده در `.github/workflows/build.yml` را روی GitHub اجرا کنید؛ EXE به‌صورت Artifact ساخته می‌شود.
اولین Restore نیاز به اینترنت دارد (System.Management, LibreHardwareMonitorLib)؛ اجرای برنامه بدون اینترنت است.

## ساختار
- `Core/Native.cs` — API های ویندوز (CPU، RAM، مسیر پردازش، پنجره‌ها، WM_CLOSE)
- `Core/Services.cs` — نمونه‌برداری پردازش‌ها، سیستم حفاظت، بستن دومرحله‌ای، Startup، سخت‌افزار، کتابخانه بازی، Snapshot بازگردانی
- `MainWindow.*` — داشبورد، اسکن، پردازش‌ها، Startup، GAMING MODE
- داده‌های برنامه فقط در `%AppData%\CPUCleaner` (games.json، boost_snapshot.json، log.txt)

## ایمنی
- پردازش‌های حیاتی، سرویس‌های ویندوز (با WMI)، Defender/امنیتی و هر فایل داخل پوشه Windows هرگز قابل بستن نیستند؛ بدون مسیر/ناشناس = Unknown.
- بستن: ابتدا Close Main Window، سپس فقط با تأیید دوم End Process. قبل از هر اقدام، دوباره ایمنی بررسی می‌شود.
- Startup: فقط پرچم StartupApproved (مثل Task Manager) تغییر می‌کند؛ هیچ فایل یا ورودی حذف نمی‌شود.
- Gaming Mode: تشخیص خودکار فقط مانیتورینگ را شروع می‌کند؛ اولویت High فقط با تیک شما؛ پایان بازی اولویت‌ها را برمی‌گرداند.

## محدودیت‌های صادقانه
- FPS: عدد معتبر نیازمند ETW/PresentMon است؛ به‌جای عدد ساختگی N/A نمایش داده می‌شود.
- دمای CPU معمولاً به Administrator و سنسور پشتیبانی‌شده نیاز دارد؛ GPU/VRAM بسته به درایور (NVIDIA/AMD/Intel) ممکن است N/A باشد.
- برنامه‌های بسته‌شده با دکمه بازگردانی دوباره اجرا می‌شوند اما وضعیت داخلی (کار ذخیره‌نشده) برنمی‌گردد.
