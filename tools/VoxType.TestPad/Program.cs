// A plain text box for Dhun's end-to-end tests: an ordinary app that is safe to close.
// TestPad.exe [file]: starts with the file's text, the cursor at the end.
ApplicationConfiguration.Initialize();
var form = new Form { Text = "Dhun TestPad", Width = 900, Height = 320, StartPosition = FormStartPosition.Manual, Left = 140, Top = 140 };
var box = new TextBox { Multiline = true, Dock = DockStyle.Fill, Font = new Font("Segoe UI", 12), AcceptsReturn = true };
if (args.Length > 0 && File.Exists(args[0])) box.Text = File.ReadAllText(args[0]);
form.Controls.Add(box);
form.Shown += (_, _) =>
{
    box.Focus();
    box.SelectionStart = box.TextLength;
};
Application.Run(form);
