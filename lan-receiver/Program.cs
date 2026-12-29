using System;
using System.Windows.Forms;

namespace LanMicReceiver
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 管理员提权后只做防火墙放行，不启动界面
            if (args.Length >= 1 && args[0] == "--fixfw")
            {
                string log;
                bool ok = Firewall.EnsureRules(out log);
                string head = ok ? "已为手机放行 UDP 50001 / 50002（所有网络类型）：" : "部分规则添加失败：";
                MessageBox.Show(head + "\r\n\r\n" + log,
                    "LanMicReceiver 防火墙", MessageBoxButtons.OK,
                    ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return;
            }

            // 内部自检：--preview <png路径> 注入 3 个假通道并把界面截成图片，不监听端口
            if (args.Length >= 3 && args[0] == "--snap")
            {
                MainForm.SnapPath = args[1];
                MainForm.SnapAfterMs = int.Parse(args[2]);
                Application.Run(new MainForm());
                return;
            }

            // 正常启动前做单实例检查：两个实例会同时绑定 5000x，把包抢一半走，表现为“有包但没通道”
            bool createdNew;
            System.Threading.Mutex one = new System.Threading.Mutex(true, "LanMicReceiver_SingleInstance", out createdNew);
            if (!createdNew)
            {
                MessageBox.Show("已经有一个 LanMicReceiver 在运行。\r\n\r\n" +
                    "两个实例会同时占用 50001/50002，音频包会被抢走一半，界面上就会出现“有包但全是静音块”。\r\n" +
                    "请先在任务管理器里结束旧进程，再启动这个。",
                    "LanMicReceiver", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (args.Length >= 2 && args[0] == "--preview")
            {
                MainForm.PreviewMode = true;
                MainForm.PreviewPath = args[1];
                Application.Run(new MainForm());
                return;
            }

            Application.Run(new MainForm());
            GC.KeepAlive(one);
        }
    }
}
