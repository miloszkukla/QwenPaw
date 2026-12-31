using Avalonia.Controls;
using QwenPaw.Creative;
using QwenPaw.Creator;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private static string MediaSize(long bytes) => bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024d:N1} KiB";

    private Control GenerateControls(CreatorProject project)
    {
        CancellationTokenSource? active = null;
        var stop = ActionButton("Stop waiting", () => active?.Cancel());
        stop.IsVisible = false;
        var generate = ActionButton("Generate media", async () =>
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
            active = source;
            try
            {
                var plan = await PrepareMediaAsync(project, source.Token);
                if (plan == null || !await ReviewMediaAsync(plan.Review, source.Token)) return;
                stop.IsVisible = true;
                _shell.Report("Waiting for the provider. Leaving this page stops the local wait.", false);
                var output = await plan.SubmitAsync(plan.Sha256, source.Token);
                active = null;
                await ReloadAsync($"Received {output.Count} {(output.Count == 1 ? "file" : "files")}. " +
                    "Select a source to share it with a linked chat.");
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                if (!Token.IsCancellationRequested)
                    _shell.Report("Stopped waiting. Check provider status before submitting again.", false);
            }
            finally
            {
                active = null;
                stop.IsVisible = false;
            }
        });
        var controls = Row(generate, stop);
        controls.DetachedFromVisualTree += (_, _) => active?.Cancel();
        return controls;
    }

    private async Task<CreationPlan?> PrepareMediaAsync(CreatorProject project, CancellationToken token)
    {
        string[] labels = ["GPT Image 2", "Qwen-Image", "Wan · Text to video", "Wan · First and last frame", "Wan · Reference video"];
        var kind = Select(labels, labels[0]);
        var prompt = Entry(hint: "Describe the result or edits", lines: 4);
        var key = Entry("OPENAI_API_KEY");
        var endpoint = Entry(hint: "Use the provider’s default endpoint");
        var size = Entry(hint: "Provider default");
        var quality = Select(["auto", "low", "medium", "high"], "auto");
        var count = Select(["1", "2", "3", "4", "5", "6"], "1");
        var model = Entry(hint: "qwen-image-2.0-pro");
        var negative = Entry(hint: "Elements to exclude");
        var extend = Toggle("Let the provider extend my prompt", true);
        var frames = Select(["720P", "1080P"], "720P");
        var ratio = Select(["16:9", "9:16", "1:1", "4:3", "3:4"], "16:9");
        var seconds = Entry("5");
        var ffmpeg = Entry(hint: "Absolute path to FFmpeg");
        var ordered = new List<string>();
        var guidance = Text("");
        var references = Stack(guidance);
        var images = project.Assets.Where(a => a.Kind == CreatorAssetKind.Image).ToArray();
        if (images.Length > 0)
        {
            var order = Text("No images selected");
            foreach (var asset in images)
            {
                var check = Toggle($"{asset.Name} · {MediaSize(asset.Size)} · {asset.Id[..6]}", false);
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) ordered.Add(asset.Id);
                    else ordered.Remove(asset.Id);
                    order.Text = ordered.Count == 0 ? "No images selected" :
                        "Order · " + string.Join(" → ", ordered.Select(id => images.Single(a => a.Id == id).Name));
                };
                references.Children.Add(check);
            }
            references.Children.Add(order);
        }
        var imageSize = Field("Image size", size);
        var gpt = Field("Quality", quality);
        var qwen = Columns(Field("Model", model), Field("Images", count));
        var avoid = Field("Negative prompt", negative);
        var aspect = Field("Aspect ratio", ratio);
        var video = Stack(Columns(Field("Resolution", frames), Field("Seconds", seconds)), aspect,
            PathField("Trusted FFmpeg executable", ffmpeg),
            Text("QwenPaw saves silent video. The provider may also process and bill for audio."));
        void Update()
        {
            int index = kind.SelectedIndex;
            foreach (var item in references.Children.OfType<CheckBox>()) item.IsChecked = false;
            key.Text = index == 0 ? "OPENAI_API_KEY" : "DASHSCOPE_API_KEY";
            endpoint.Text = "";
            size.Text = "";
            size.PlaceholderText = index == 0 ? "1024x1024" : "Provider default · e.g. 2048*2048";
            references.IsVisible = index != 2;
            guidance.Text = index switch
            {
                3 => "Select the first frame and optionally a last frame, in order.",
                4 => "Select one to five reference images, in order.",
                _ => "For an edit, choose the images to upload in order. Leave unchecked to generate a new image."
            };
            if (images.Length == 0) guidance.Text = index >= 3
                ? "Import reference images into this project first." : "This request will generate a new image.";
            imageSize.IsVisible = index is 0 or 1;
            gpt.IsVisible = index == 0;
            qwen.IsVisible = index == 1;
            avoid.IsVisible = index is 1 or 2;
            video.IsVisible = index >= 2;
            aspect.IsVisible = index != 3;
            extend.IsVisible = index != 0;
        }
        kind.SelectionChanged += (_, _) => Update();
        Update();
        CreationRequest? request = null;
        var body = Stack(Field("Operation", kind), Field("Prompt", prompt), references,
            Field("API key environment variable", key), Columns(imageSize, gpt), qwen, video, avoid, extend,
            new Expander { Header = "Custom API endpoint", Content = Field("Trusted HTTPS base URL", endpoint) });
        if (!await WindowActions.DialogAsync(Owner, "Generate media", body, "Review request", validate: () =>
        {
            int index = kind.SelectedIndex;
            var provider = index switch { 0 => CreativeProvider.GptImage2, 1 => CreativeProvider.QwenImage, _ => CreativeProvider.Wan27 };
            var mode = index switch
            {
                2 => CreationMode.TextVideo, 3 => CreationMode.FrameVideo, 4 => CreationMode.ReferenceVideo, _ => CreationMode.Image
            };
            var settings = new CreativeOptions(provider, Value(key), Optional(endpoint), Ffmpeg: index >= 2 ? Value(ffmpeg) : null);
            settings.Validate();
            if (Value(prompt).Length == 0) throw new ArgumentException("Enter a prompt.");
            if (index == 3 && ordered.Count is not (1 or 2) || index == 4 && ordered.Count is < 1 or > 5)
                throw new ArgumentException("Select the required project images in order.");
            request = new(settings, mode, Value(prompt), index < 2 ? Optional(size) : null,
                index == 1 ? count.SelectedIndex + 1 : 1, index == 0 ? (string?)quality.SelectedItem : null,
                index == 1 ? Optional(model) : null, index is 1 or 2 ? Optional(negative) : null,
                index == 0 || extend.IsChecked == true, index >= 2 ? (string)frames.SelectedItem! : "720P",
                index is 2 or 4 ? (string)ratio.SelectedItem! : "16:9", index >= 2 ? int.Parse(Value(seconds)) : 5);
        }, token: token)) return null;
        return await Host.PrepareCreationAsync(_agentId, project.Id, request!,
            request!.Mode == CreationMode.TextVideo ? [] : ordered, token);
    }

    private Task<bool> ReviewMediaAsync(CreationReview plan, CancellationToken token)
    {
        var request = plan.Request;
        var body = Stack(Text(plan.Model, "label"), Selectable(plan.Endpoint.AbsoluteUri),
            Text($"Credential · {request.Connection.KeyVariable}"), Text("Prompt", "label"), Selectable(request.Prompt));
        if (request.NegativePrompt != null) body.Children.Add(Selectable("Exclude · " + request.NegativePrompt));
        if (request.Connection.Provider != CreativeProvider.GptImage2)
            body.Children.Add(Text("Provider prompt extension · " + (request.PromptExtend ? "on" : "off")));
        if (plan.Inputs.Count > 0)
        {
            body.Children.Add(Text("Images to upload in order", "label"));
            foreach (var input in plan.Inputs)
                body.Children.Add(Selectable($"{input.Name} · {MediaSize(input.Bytes)} · {input.Id[..6]}"));
        }
        if (request.Mode == CreationMode.Image)
            body.Children.Add(Text($"{request.Count} {(request.Count == 1 ? "image" : "images")} · {request.Size ?? "Default size"}" +
                (request.Quality != null ? $" · Quality {request.Quality}" : "")));
        else
        {
            body.Children.Add(Text($"Silent video · {request.Seconds}s · {request.Resolution}" +
                (request.Mode != CreationMode.FrameVideo ? " · " + request.Ratio : "")));
            body.Children.Add(Selectable("FFmpeg · " + request.Connection.Ffmpeg));
        }
        body.Children.Add(Text($"Results go to {plan.ProjectName}. Provider charges may apply. " +
            "Stopping the local wait may leave a remote job running."));
        return WindowActions.DialogAsync(Owner, "Review generation", body, "Submit to provider", token: token);
    }
}
