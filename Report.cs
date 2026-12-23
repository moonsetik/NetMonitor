using System;
using System.Linq;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace NetMonitor;

internal static class Report
{
    static Report() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    public static void Save(System.IO.Stream path, DateTime start, Usage[] rows)
    {
        using var pdf = new PdfDocument();
        pdf.Info.Title = Lang.Pick("NetMonitor — статистика сеанса","NetMonitor — session statistics");
        var normal = new XFont("Arial",10);
        var title = new XFont("Arial",18,XFontStyleEx.Bold);
        var end = DateTime.Now;
        int pages = Math.Max(1,(rows.Length+31)/32);
        for(int i=0;i<pages;i++)
        {
            var page = pdf.AddPage();
            page.Size = PdfSharp.PageSize.A4;
            using var g = XGraphics.FromPdfPage(page);
            g.DrawString(Lang.Pick("NetMonitor   /   Статистика сеанса","NetMonitor   /   Session statistics"),title,XBrushes.RoyalBlue,36,52);
            g.DrawString($"{start:g}  —  {end:g}",normal,XBrushes.Black,36,78);
            g.DrawString((Lang.English ? $"Received: {Usage.Format(rows.Sum(x=>x.Down))}     Sent: {Usage.Format(rows.Sum(x=>x.Up))}     Total: {Usage.Format(rows.Sum(x=>x.Total))}" : $"Получено: {Usage.Format(rows.Sum(x=>x.Down))}     Отправлено: {Usage.Format(rows.Sum(x=>x.Up))}     Всего: {Usage.Format(rows.Sum(x=>x.Total))}"),normal,XBrushes.Black,36,100);
            int y = 135;
            void Line(string name,string down,string up,string sum)
            {
                string[] cells = [name, down, up, sum];
                int[] left = [36,255,365,475];
                for(int j=0;j<4;j++)
                    g.DrawString(cells[j],normal,XBrushes.Black,left[j],y);
                g.DrawLine(XPens.LightGray,36,y+6,560,y+6);
                y += 19;
            }
            Line(Lang.Pick("Приложение","Application"),Lang.Pick("Получено","Received"),Lang.Pick("Отправлено","Sent"),Lang.Pick("Всего","Total"));
            foreach(var r in rows.Skip(i*32).Take(32))
            {
                string name = r.Name;
                while(g.MeasureString(name,normal).Width>205) name = name[..^2]+"…";
                Line(name,r.Received,r.Sent,Usage.Format(r.Total));
            }
            g.DrawString((Lang.English ? $"TCP and UDP, including LAN     •     {i+1} / {pages}" : $"TCP и UDP, включая локальную сеть     •     {i+1} / {pages}"),normal,XBrushes.Gray,36,800);
        }
        pdf.Save(path);
    }
}
