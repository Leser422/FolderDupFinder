using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("FolderDupFinder")]
[assembly: AssemblyProduct("FolderDupFinder")]
[assembly: AssemblyDescription("Finds files with identical content across two folders")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace FolderDupFinder
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            float zoom = 1f;
            L.Load();
#if SELFTEST
            foreach (var a in args) if (a.StartsWith("--scale=")) zoom = float.Parse(a.Substring(8), System.Globalization.CultureInfo.InvariantCulture);
            L.Zh = args.Contains("--lang=zh");
            if (Array.FindIndex(args, a => a.StartsWith("--scale=")) < 0)
#endif
            NativeMethods.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                MessageBox.Show(L.T("Something went wrong:\n\n", "程序遇到错误：\n\n") + e.Exception.Message, MainForm.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            Theme.Init(zoom);
            var form = new MainForm();
#if SELFTEST
            form.EnableSelfTest(args);
#endif
            Application.Run(form);
        }
    }
}
