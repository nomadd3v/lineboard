using System;
using System.Windows.Forms;

namespace LineBoard.PrinterInstaller;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new InstallerForm());
    }
}
