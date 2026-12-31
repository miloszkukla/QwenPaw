namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void ChromeSettings()
    {
        var origin = Entry(hint: "https://docs.example.org");
        Add(Card(Text("Share a visible Chrome tab", "section"),
            Text("For one message in your current chat, the model can request reading progress, scroll one step " +
                "or ask for text you select. Review each request in the extension popup. Approved text goes to " +
                "your model and is saved in this conversation. Keep private information out of the selection."),
            Text("Send your request here first. Then open the QwenPaw Visible Tab popup on the page, enter the " +
                "one-use code and keep the popup visible. Changing pages or closing the popup ends the share."),
            Field("Allowed HTTPS origin", origin),
            ActionButton("Start pairing", () => _shell.ShareChrome(Value(origin)), "primary")),
            Card(Text("First-time setup", "section"),
                Text("Use the installed QwenPaw CLI to export the companion into a new private folder."),
                Selectable("qwenpaw chrome export ./qwenpaw-chrome", true),
                Text("Register com.qwenpaw.visible.json with Chrome for your user account, then load the " +
                    "visible-tab folder as an unpacked extension. Check the extension ID before pairing."),
                Selectable(Chrome.ChromePackage.ExtensionId, true),
                Text("Exporting leaves Chrome and your operating system settings unchanged. The separate " +
                    "Browser connection uses an isolated profile.")));
    }
}
