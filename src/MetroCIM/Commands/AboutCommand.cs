using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace MetroCIM.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class AboutCommand : IExternalCommand
{
    public const string Title = "About";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        using Bitmap sample1 = LoadSample("MetroCIM.Resources.about_sample_1.jpg");
        using Bitmap sample2 = LoadSample("MetroCIM.Resources.about_sample_2.jpg");
        using var titleFont = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Point);
        using var headingFont = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Point);
        using var bodyFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);

        using var form = new System.Windows.Forms.Form();
        DialogStyle.Apply(form, Title);
        form.ClientSize = new Size(560, 640);

        var scroll = new System.Windows.Forms.Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true
        };
        int width = form.ClientSize.Width - 24 - SystemInformation.VerticalScrollBarWidth;
        int y = 16;

        AddText(scroll, ref y, width, "About the tool", titleFont, 14);
        AddText(
            scroll,
            ref y,
            width,
            "This tool improves Revit exports to glTF, XKT and IFC. The exported model matches what you set up in your Revit view.",
            bodyFont,
            14);
        AddText(scroll, ref y, width, "True colors, fittings fixed.", headingFont, 4);
        AddText(
            scroll,
            ref y,
            width,
            "Each export uses the correct color codes, so the colors you set in your Revit view appear unchanged in all three formats. Fitting colors, which were often wrong or missing in exports, are now fixed. Fittings now match the straight cable tray sections and the rest of the model.",
            bodyFont,
            14);
        AddText(scroll, ref y, width, "Better cable tray geometry.", headingFont, 4);
        AddText(
            scroll,
            ref y,
            width,
            "Cable trays are exported as a thin layer with their real shape. They are no longer exported as a solid block. The model stays lighter and more accurate, and trays can be read clearly, including in busy MEP areas.",
            bodyFont,
            16);
        AddPicture(scroll, ref y, width, sample1);
        AddPicture(scroll, ref y, width, sample2);
        scroll.AutoScrollMinSize = new Size(0, y);

        form.Controls.Add(scroll);
        Button ok = DialogStyle.CommandButton("OK", DialogResult.OK);
        DialogStyle.AddButtons(form, ok);
        form.AcceptButton = ok;
        form.CancelButton = ok;
        form.ShowDialog();
        return Result.Succeeded;
    }

    private static void AddText(System.Windows.Forms.Control parent, ref int y, int width, string text, Font font, int gapBelow)
    {
        var label = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(width, 0),
            UseMnemonic = false,
            Font = font,
            Text = text
        };
        Size size = label.GetPreferredSize(new Size(width, 0));
        label.Size = size;
        label.Location = new System.Drawing.Point(12, y);
        parent.Controls.Add(label);
        y += size.Height + gapBelow;
    }

    private static void AddPicture(System.Windows.Forms.Control parent, ref int y, int width, System.Drawing.Image image)
    {
        int height = (int)Math.Round(width * (image.Height / (double)image.Width));
        var picture = new PictureBox
        {
            Image = image,
            SizeMode = PictureBoxSizeMode.Zoom,
            Location = new System.Drawing.Point(12, y),
            Size = new Size(width, height)
        };
        parent.Controls.Add(picture);
        y += height + 12;
    }

    private static Bitmap LoadSample(string resourceName)
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
            throw new InvalidOperationException($"Missing resource {resourceName}.");

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        copy.Position = 0;
        using var loaded = Image.FromStream(copy);
        return new Bitmap(loaded);
    }
}
