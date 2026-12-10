// 单文件外壳：把主程序 deflate 后当资源塞进来，运行时解压到内存再 Assembly.Load。
//
// 主程序编出来约 125KB（IL 约 72KB、元数据约 50KB），deflate 后约 46%；
// 最终仍是一个文件、双击就能用，体积只有原来的六成。
//
// 必须和主程序用同样的 STA 线程：Main 里有 Application.Run，OLE/剪贴板都要求 STA，
// 外壳没有 [STAThread] 的话，载入后一碰剪贴板就抛异常。
// 参数原样转发，所以 --write-icon 这类开关从最终 exe 上直接可用。

using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

static class Pack
{
    const string Payload = "ScreenDimmer.Payload";

    [STAThread]
    static void Main(string[] args)
    {
        Assembly self = Assembly.GetExecutingAssembly();
        using (Stream raw = self.GetManifestResourceStream(Payload))
        {
            if (raw == null)
            {
                MessageBox.Show("安装包损坏：缺少主程序数据。", "屏幕变暗滤镜",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            using (DeflateStream zip = new DeflateStream(raw, CompressionMode.Decompress))
            using (MemoryStream buffer = new MemoryStream())
            {
                zip.CopyTo(buffer);
                try
                {
                    Assembly main = Assembly.Load(buffer.ToArray());
                    main.EntryPoint.Invoke(null, new object[] { args });
                }
                catch (TargetInvocationException ex)
                {
                    // 主程序自己抛出来的异常：把原始异常亮出来，别只给个
                    // "Exception has been thrown by the target of an invocation."
                    Exception inner = ex.InnerException ?? ex;
                    MessageBox.Show(inner.ToString(), "屏幕变暗滤镜 启动失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.ToString(), "屏幕变暗滤镜 启动失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
    }
}
