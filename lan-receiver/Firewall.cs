using System;
using System.Diagnostics;
using System.Security.Principal;

namespace LanMicReceiver
{
    /// <summary>Windows 防火墙放行：手机开热点/电脑开热点都涉及“公用网络”，默认会挡入站 UDP。</summary>
    internal static class Firewall
    {
        public static readonly int[] Ports = new int[] { 50001, 50002 };

        public static bool IsElevated()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal p = new WindowsPrincipal(id);
                    return p.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string RuleName(int port)
        {
            return "LanMic UDP " + port;
        }

        private static string Netsh(string args, out int exitCode)
        {
            ProcessStartInfo psi = new ProcessStartInfo("netsh", args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(5000);
                exitCode = p.HasExited ? p.ExitCode : -1;
                return output;
            }
        }

        public static bool RuleExists(int port)
        {
            int code;
            Netsh("advfirewall firewall show rule name=\"" + RuleName(port) + "\"", out code);
            return code == 0;
        }

        /// <summary>确保两个 UDP 端口在所有网络类型（含“公用”）上入站放行；返回是否全部就绪。</summary>
        public static bool EnsureRules(out string log)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            bool ok = true;

            foreach (int port in Ports)
            {
                if (RuleExists(port))
                {
                    sb.Append(port + ": 已有放行规则\r\n");
                    continue;
                }

                int code;
                string outp = Netsh("advfirewall firewall add rule name=\"" + RuleName(port) +
                    "\" dir=in action=allow protocol=UDP localport=" + port +
                    " profile=any enable=yes", out code);
                if (code == 0)
                {
                    sb.Append(port + ": 已添加放行规则（所有网络类型）\r\n");
                }
                else
                {
                    ok = false;
                    sb.Append(port + ": 添加失败（" + code + "）" + outp.Trim() + "\r\n");
                }
            }

            log = sb.ToString();
            return ok;
        }

        /// <summary>以管理员身份重启自身并只做“放行”动作。</summary>
        public static bool RunSelfElevatedFix()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = System.Windows.Forms.Application.ExecutablePath;
                psi.Arguments = "--fixfw";
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
