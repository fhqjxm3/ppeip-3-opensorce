using ZwSoft.ZwCAD.ApplicationServices;

namespace ppiep.Cad.ZWCAD;

public static class CommandDispatch
{
        public static bool HasDocument() => Application.DocumentManager.MdiActiveDocument != null;

    public static void Run(string command)
    {
        try
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                System.Windows.MessageBox.Show(
                    "도면을 먼저 열거나 새로 만드세요.", "빠이프",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                return;
            }
            doc.SendStringToExecute("\x03\x03" + command + "\n", true, false, false);
        }
        catch (System.Exception ex)
        {
            ReportError(ex.Message);
        }
    }

        public static void ReportError(string message)
    {
        try
        {
            Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                "\n빠이프 오류: " + message + "\n");
        }
        catch {  }
        System.Windows.MessageBox.Show(message, "빠이프 — 오류",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }
}
