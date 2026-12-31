# QwenPaw.Creative

The .NET 11 client implements the seven operations in [GPT Image 2](../../../plugins/tool/gpt-image2/gpt_image2_tool.py), [Qwen-Image](../../../plugins/tool/qwen-image/qwen_image_tool.py) and [Wan 2.7](../../../plugins/tool/wan27/wan27_tool.py). All requests are explicit and may incur provider charges. Constructing a client validates configuration without requesting credentials or contacting a provider. The library registers no tools and performs no background submissions.

## Host API

Choose the provider, endpoint, credential variable and local tools in the trusted host. Display the exact prompt, references, output count and provider before the user submits a request. Image references accept bytes selected by the host or a public URL for the provider to read. A prompt or reference string can never instruct the client to read a local path.

```csharp
using QwenPaw.Creative;

var settings = new CreativeOptions(CreativeProvider.QwenImage, "PAW_QWEN_IMAGE_KEY",
    BaseUrl: "https://dashscope-intl.aliyuncs.com/api/v1").Validate();
var images = new CreativeClient(settings);
var reference = ImageReference.FromBytes(selectedBytes);
var request = new ImageRequest(approvedPrompt, Size: "2048*2048", Count: 1);
IReadOnlyList<CreativeAsset> output = await images.EditAsync(request, [reference], token);
```

Each `CreativeAsset` carries a generated plain `Name`, detected `MediaType` and in-memory `byte[] Data`. The host controls saving and import into a selected project. For [Creator](../QwenPaw.Creator/README.md), pass each approved result's filename and data to `CreatorService.AddAssetAsync`. No signed download links are returned.

For an interactive review, use `PrepareImages` or `PrepareVideo` to validate and freeze the operation before resolving credentials. Inspect the returned model and endpoint and call `SubmitAsync` once after approval. QwenPaw's desktop and CLI use `PawHost.PrepareCreationAsync` to bind that review to a project, its revision, the exact settings, prompt and ordered reference hashes. `CreatorService.AddGeneratedAsync` imports the output group without changing the existing agent selection.

| Upstream operation | Provider | Method and request |
| --- | --- | --- |
| `generate_image_gpt` | `GptImage2` | `GenerateAsync(new ImageRequest(prompt, Quality: "auto"), token)` |
| `edit_image_gpt` | `GptImage2` | `EditAsync(request, references, token)` |
| `generate_image_qwen` | `QwenImage` | `GenerateAsync(new ImageRequest(prompt, Model: "qwen-image-2.0-pro"), token)` |
| `edit_image_qwen` | `QwenImage` | `EditAsync(request, references, token)` |
| `text_to_video_wan` | `Wan27` | `TextToVideoAsync(new WanTextRequest(prompt), token)` |
| `image_to_video_wan` | `Wan27` | `ImageToVideoAsync(new WanFrameRequest(prompt, FirstFrame: image), token)` |
| `reference_to_video_wan` | `Wan27` | `ReferenceToVideoAsync(new WanReferenceRequest(prompt, selectedImages), token)` |

### Images

- GPT Image 2 uses `gpt-image-2` and one output. JSON edits accept 1–16 ordered `image_url` entries. Sizes include `1024x1024` (default), `1024x1536`, `1536x1024` and `auto`. The upstream generation-only sizes `1024x1792` and `1792x1024` are also accepted. Quality is `auto`, `low`, `medium` or `high`. The client omits `input_fidelity` and expects inline `b64_json`.
- Qwen-Image uses the [upstream generation and edit model lists](../../../plugins/tool/qwen-image/plugin.json), defaulting to `qwen-image-2.0-pro`. It sends ordered references before the text instruction. Supply up to three images, or one for the original `qwen-image-edit`. Sizes use `width*height`. Edits omit an unspecified size. Generation defaults to `2048*2048` for the 2.0 family and `1328*1328` for earlier models. Set `NegativePrompt` and `PromptExtend` as needed. The 2.0 family and edit-plus allow 1–6 outputs. Other models use one.
- `ImageReference.FromBytes` accepts PNG, JPEG or WebP signatures up to 16 MiB. Inline DashScope images are limited to 7 MiB each. Combined inline input is capped at 32 MiB. `ImageReference.FromUrl` accepts public HTTP or HTTPS addresses. The provider receives the entire URL including any query string. Use only references authorized for disclosure.

### Video

```csharp
var wan = new CreativeClient(new CreativeOptions(CreativeProvider.Wan27,
    "PAW_WAN_KEY", Ffmpeg: trustedCreatorFfmpegPath));
CreativeAsset video = await wan.ImageToVideoAsync(
    new WanFrameRequest(approvedPrompt, FirstFrame: first, LastFrame: last, Duration: 5), token);
```

Wan 2.7 can [generate audio automatically](https://www.alibabacloud.com/help/en/model-studio/text-to-video-api-reference/) even without an audio input. **Silent output defaults to true.** This controls the returned file. The provider may still process and bill for an audio-bearing source. The client checks the selected local FFmpeg executable before submission, copies only the first video stream, disables external media references and verifies a single video track in the resulting MP4. Failure stops delivery. Setting `Silent: false` explicitly retains the source including any audio and skips FFmpeg.

- Use `720P` or `1080P`, 2–15 seconds, and a prompt up to 5,000 characters. Text and reference requests accept `16:9`, `9:16`, `1:1`, `4:3` or `3:4`. Defaults are 720P, five seconds, 16:9 and prompt extension enabled.
- Text requests allow a negative prompt and an optional public `AudioUrl`. [Image-driven requests](https://www.alibabacloud.com/help/en/model-studio/wan-image-to-video-guide) accept a first frame, optionally paired with a last frame or a public `DrivingAudioUrl`. For continuation supply only `FirstClipUrl`. Audio can guide motion even when the returned file is silent.
- [Reference requests](https://www.alibabacloud.com/help/en/model-studio/video-to-video-guide) use one to five combined image and video references, including at least one image. The client keeps images first, videos second and an optional first frame last. Videos, clips and audio require public URLs.

## Transport and limits

| Provider | Default API root | Total deadline | Configurable range |
| --- | --- | --- | --- |
| GPT Image 2 | `https://api.openai.com/v1` | 60 s | 10–300 s |
| Qwen-Image | `https://dashscope.aliyuncs.com/api/v1` | 120 s | 30–600 s |
| Wan 2.7 | `https://dashscope.aliyuncs.com/api/v1` | 600 s | 60–1,800 s |

- `BaseUrl` can name a public HTTPS origin, API prefix or matching full operation endpoint. Select a credential for the intended provider and region. `KeyVariable` names a host environment variable resolved once per operation. Credential rotation affects later calls. The provider's bearer is confined to submission and same-root status requests.
- The [public network transport](../QwenPaw.Web/PublicNetwork.cs) checks resolved addresses and connects to an approved address. Requests disable redirects, proxies, cookies and decompression. Results use a separate unauthenticated HTTPS client. Provider-supplied polling URLs are ignored.
- The client submits once and polls accepted jobs every five seconds. The deadline covers submission, polling, download and local processing. Caller cancellation stops local work. A submitted remote job can continue after cancellation or an interrupted response. Check provider status before deciding to submit again.
- Signed image downloads are limited to 16 MiB each and 48 MiB per request. Video files are limited to 32 MiB. Type and size checks apply to streamed bodies with or without a declared length. The library checks signatures and MP4 track metadata. A trusted host should isolate any decoder used to display untrusted content.
- Silent copying is capped at 60 seconds within the request deadline. The process receives fixed command arguments and a reduced environment. Temporary files are removed on exit. Use a protected executable and temp location. A forced host termination can leave temporary data.
- Invalid settings or request combinations throw argument exceptions before dispatch. Handle `CreativeException`, `TimeoutException` and caller cancellation separately. Provider bodies, native diagnostics and signed URLs are omitted from service errors.

## Offline verification

Run `dotnet test tests/QwenPaw.Creative.Tests -c Release` from the `dotnet` directory. Tests use injected HTTP handlers, synthetic credentials, inert file-signature and MP4 track-layout probes, and a POSIX executable stub for stream-copy checks. They contact no provider, run no media codec and create no playable media. Live model availability, billing, rendering and actual FFmpeg conversion remain unverified.
