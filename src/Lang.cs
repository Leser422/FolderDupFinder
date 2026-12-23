using System;
using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace FolderDupFinder
{
    /// <summary>界面语言：默认英文，可以切换成中文。每处文字都把英文和中文写在一起。</summary>
    static class L
    {
        const string Key = @"Software\FolderDupFinder";
        static readonly Plural plural = new Plural();

        public static volatile bool Zh;

        public static string T(string en, string zh) { return Zh ? zh : en; }

        /// <summary>带数字的句子。英文里用 {0:file|files} 这样的写法选单数或复数。</summary>
        public static string F(string en, string zh, params object[] args) { return string.Format(plural, T(en, zh), args); }

        /// <summary>读取上次选的语言。没选过就是英文。</summary>
        public static void Load()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) Zh = k != null && Equals(k.GetValue("Language"), "zh"); }
            catch (Exception) { }
        }

        /// <summary>记住选的语言。选回默认的英文时，把记录整个删掉，不在系统里留东西。</summary>
        public static void Save()
        {
            try
            {
                if (!Zh) { Registry.CurrentUser.DeleteSubKeyTree(Key, false); return; }
                using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue("Language", "zh");
            }
            catch (Exception) { }       // 记不住也不影响使用
        }

        sealed class Plural : IFormatProvider, ICustomFormatter
        {
            public object GetFormat(Type t) { return t == typeof(ICustomFormatter) ? this : null; }

            public string Format(string format, object arg, IFormatProvider provider)
            {
                int bar = format == null ? -1 : format.IndexOf('|');
                if (bar >= 0) return Convert.ToInt64(arg) == 1 ? format.Substring(0, bar) : format.Substring(bar + 1);
                var f = arg as IFormattable;
                return f != null ? f.ToString(format, CultureInfo.CurrentCulture) : Convert.ToString(arg);
            }
        }
    }

    /// <summary>读写文件时的错误。文字在显示时才决定用哪种语言，所以切换语言后也会跟着变。</summary>
    sealed class FileError : IOException
    {
        readonly Func<string> text;

        public FileError(Func<string> text, int hresult = unchecked((int)0x80131620)) : base("", hresult) { this.text = text; }

        public override string Message { get { return text(); } }
    }
}
