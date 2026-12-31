using System.Text.Json;

namespace QwenPaw.ComputerUse.Tests;

public sealed class ToolAdapterTests
{
    private static ToolCommand Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ToolAdapter.Parse(document.RootElement);
    }

    private static ComputerUseResult Format(ToolCommand command, object result) =>
        ToolAdapter.Format(command, JsonSerializer.SerializeToElement(result));

    private static ToolCommand Observe() => Parse("""{"action":"observe_window","window_id":"42"}""");

    [Theory]
    [InlineData("""{"action":"list_apps"}""", "list_apps", "{}", false)]
    [InlineData("""{"action":"list_windows"}""", "list_windows", "{}", false)]
    [InlineData("""{"action":"list_windows","app":"Editor"}""", "list_windows", """{"app":"Editor"}""", false)]
    [InlineData("""{"action":"observe_window","window_id":"42"}""", "observe_window", """{"window_id":"42"}""", false)]
    [InlineData("""{"action":"launch_app","app":"app:test"}""", "launch_app", """{"app":"app:test"}""", false)]
    [InlineData("""{"action":"close_window"}""", "close_window", "{}", true)]
    [InlineData("""{"action":"wait"}""", "wait", """{"wait_ms":500}""", false)]
    [InlineData("""{"action":"wait","wait_ms":0}""", "wait", """{"wait_ms":0}""", false)]
    [InlineData("""{"action":"stop"}""", "stop", "{}", false)]
    [InlineData("""{"action":"click","element_id":"uia-2"}""", "click",
        """{"element_id":"uia-2","button":"left","count":1}""", true)]
    [InlineData("""{"action":"double_click","screenshot_id":"s-1","x":0,"y":1599}""", "click",
        """{"screenshot_id":"s-1","x":0,"y":1599,"button":"left","count":2}""", true)]
    [InlineData("""{"action":"right_click","element_id":"ax-7"}""", "click",
        """{"element_id":"ax-7","button":"right","count":1}""", true)]
    [InlineData("""{"action":"scroll","screenshot_id":"s","x":10,"y":12,"delta_y":-1200}""", "scroll",
        """{"screenshot_id":"s","x":10,"y":12,"delta_y":-1200}""", true)]
    [InlineData("""{"action":"drag","source_element_id":"ax-1","target_element_id":"ax-2"}""", "drag",
        """{"source_element_id":"ax-1","target_element_id":"ax-2"}""", true)]
    [InlineData("""{"action":"drag","screenshot_id":"s","start_x":1,"start_y":2,"end_x":3,"end_y":4}""", "drag",
        """{"screenshot_id":"s","start_x":1,"start_y":2,"end_x":3,"end_y":4}""", true)]
    [InlineData("""{"action":"type","text":"  你好\n🚀  "}""", "type_text", """{"text":"  你好\n🚀  "}""", true)]
    [InlineData("""{"action":"press_key","key":"CTRL + SHIFT + X"}""", "press_key", """{"key":"CTRL+SHIFT+X"}""", true)]
    [InlineData("""{"action":"invoke","element_id":"ax-1"}""", "invoke_element", """{"element_id":"ax-1"}""", true)]
    [InlineData("""{"action":"begin_text_edit","element_id":"ax-1"}""", "invoke_element",
        """{"element_id":"ax-1","expects_text_input":true}""", true)]
    [InlineData("""{"action":"set_value","element_id":"ax-1","value":""}""", "set_value",
        """{"element_id":"ax-1","value":""}""", true)]
    public void MapsOnlyTheNativeArgumentsAndKeepsThemAlive(string input, string method, string expected, bool observed)
    {
        var command = Parse(input);
        using var source = JsonDocument.Parse(input);
        using var parameters = JsonDocument.Parse(expected);
        Assert.Equal(source.RootElement.GetProperty("action").GetString(), command.Action);
        Assert.Equal(method, command.Method);
        Assert.Equal(observed, command.RequiresObservation);
        Assert.Equal(1, command.Cost);
        Assert.Equal(10000, command.DeadlineMs);
        Assert.True(JsonElement.DeepEquals(parameters.RootElement, command.Parameters));
    }

    [Theory]
    [InlineData(false, 100)]
    [InlineData(true, 30000)]
    public void KeyboardArrayOrEncodedArrayCountsCharactersAndChargesEveryStep(bool encoded, int timeout)
    {
        string text = string.Concat(Enumerable.Repeat("🚀", 512));
        object[] steps = [new { action = "type", text }, new { action = "press_key", key = "TAB" }];
        object input = encoded ? JsonSerializer.Serialize(steps) : steps;
        var command = ToolAdapter.Parse(JsonSerializer.SerializeToElement(new { action = "sequence", steps = input, timeout_ms = timeout }));
        Assert.Equal(2, command.Cost);
        Assert.Equal(timeout, command.DeadlineMs);
        Assert.Equal("sequence", command.Method);
        Assert.True(command.RequiresObservation);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { steps }), command.Parameters));
        steps[0] = new { action = "type", text = text + "x" };
        Invalid(JsonSerializer.Serialize(new { action = "sequence", steps }));
    }

    private static void Invalid(string input)
    {
        var error = Assert.Throws<ComputerUseException>(() => Parse(input));
        Assert.Equal("invalid_request", error.Code);
        Assert.Equal("invalid_request", error.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"action":true}""")]
    [InlineData("""{"action":"hello"}""")]
    [InlineData("""{"action":"end_turn"}""")]
    [InlineData("""{"action":"type_text","text":"x"}""")]
    [InlineData("""{"action":"list_apps","action":"stop"}""")]
    [InlineData("""{"action":"list_apps","a\u0063tion":"stop"}""")]
    [InlineData("""{"action":"list_apps","params":{}}""")]
    [InlineData("""{"action":"list_apps","request_id":"other"}""")]
    [InlineData("""{"action":"stop","meta":{"session_id":"other"}}""")]
    [InlineData("""{"action":"wait","deadline_ms":300}""")]
    [InlineData("""{"action":"wait","wait_ms":-1}""")]
    [InlineData("""{"action":"wait","wait_ms":30001}""")]
    [InlineData("""{"action":"wait","wait_ms":false}""")]
    [InlineData("""{"action":"list_apps","timeout_ms":99}""")]
    [InlineData("""{"action":"list_apps","timeout_ms":30001}""")]
    [InlineData("""{"action":"launch_app","app":" "}""")]
    [InlineData("""{"action":"launch_app","app":"a\nb"}""")]
    [InlineData("""{"action":"launch_app","app":"app:x","approved":true}""")]
    [InlineData("""{"action":"observe_window","window_id":10}""")]
    [InlineData("""{"action":"observe_window","window_id":"42","observation_id":"private"}""")]
    [InlineData("""{"action":"close_window","window_id":"42"}""")]
    [InlineData("""{"action":"close_window","observation_id":"private"}""")]
    [InlineData("""{"action":"invoke","element_id":"e","expects_text_input":true}""")]
    [InlineData("""{"action":"set_value","element_id":"e"}""")]
    [InlineData("""{"action":"type","text":""}""")]
    [InlineData("""{"action":"type","text":"x\u0000y"}""")]
    [InlineData("""{"action":"type","text":"\ud800"}""")]
    [InlineData("""{"action":"press_key","key":"  "}""")]
    [InlineData("""{"action":"press_key","key":"CTRL++A"}""")]
    [InlineData("""{"action":"press_key","key":"CTRL+CMD+SHIFT+ALT+X"}""")]
    [InlineData("""{"action":"press_key","key":"X;Y"}""")]
    [InlineData("""{"action":"click","x":10,"y":10}""")]
    [InlineData("""{"action":"click","screenshot_id":"s","y":10}""")]
    [InlineData("""{"action":"click","screenshot_id":"s","x":0.5,"y":0}""")]
    [InlineData("""{"action":"click","screenshot_id":"s","x":"1","y":0}""")]
    [InlineData("""{"action":"click","screenshot_id":"s","x":-1,"y":10}""")]
    [InlineData("""{"action":"click","screenshot_id":"s","x":1600,"y":10}""")]
    [InlineData("""{"action":"click","element_id":"ax-1","screenshot_id":"s","x":0,"y":0}""")]
    [InlineData("""{"action":"click","element_id":"ax-1","count":4}""")]
    [InlineData("""{"action":"click","element_id":"ax-1","button":"unknown"}""")]
    [InlineData("""{"action":"right_click","element_id":"ax-1","button":"left"}""")]
    [InlineData("""{"action":"double_click","element_id":"ax-1","count":1}""")]
    [InlineData("""{"action":"scroll","screenshot_id":"s","x":0,"y":0,"delta_y":0}""")]
    [InlineData("""{"action":"scroll","screenshot_id":"s","x":0,"y":0,"delta_y":1201}""")]
    [InlineData("""{"action":"drag","source_element_id":"e"}""")]
    [InlineData("""{"action":"drag","source_element_id":"e","target_element_id":"f","start_x":0}""")]
    [InlineData("""{"action":"sequence","steps":[]}""")]
    [InlineData("""{"action":"sequence","steps":"bad-json"}""")]
    [InlineData("""{"action":"sequence","steps":[{"action":"click","element_id":"e"}]}""")]
    [InlineData("""{"action":"sequence","steps":[{"action":"press_key","key":"TAB","turn_id":"other"}]}""")]
    [InlineData("""{"action":"sequence","steps":[{"action":"type","text":"a","text":"b"}]}""")]
    public void RejectsUntrustedOrAmbiguousArguments(string input) => Invalid(input);

    [Fact]
    public void RejectsOversizedAndDuplicateEncodedSequenceSteps()
    {
        var steps = Enumerable.Repeat(new { action = "type", text = "a" }, 21);
        Invalid(JsonSerializer.Serialize(new { action = "sequence", steps }));
        Invalid(JsonSerializer.Serialize(new { action = "sequence", steps = """[{"action":"type","text":"a","text":"b"}]""" }));
        Invalid(JsonSerializer.Serialize(new { action = "type", text = new string('a', 16385) }));
        Invalid(JsonSerializer.Serialize(new { action = "sequence", steps = new[]
        {
            new { action = "type", text = new string('a', 256) }, new { action = "type", text = new string('b', 257) }
        } }));
    }

    [Fact]
    public void ObservationRendersOneSemanticLinePerElementAndKeepsImagesSeparate()
    {
        const string url = "data:image/jpeg;base64,AQIDBA==";
        var result = Format(Observe(), new
        {
            observation_id = "private-observation",
            window = new { id = "42", title = "Editor", observation_id = "private-nested" },
            viewport = new { width = 800, height = 600 },
            screenshots = new[]
            {
                new { id = "screenshot-1", url, width = 800, height = 600, data = "private-binary" }
            },
            accessibility = new
            {
                available = true,
                focused_element = "uia-2 Edit",
                document_text = "hello",
                elements = new object[]
                {
                    new { id = "uia-0", role = "Window", name = "Editor", bounds = new[] { 10, 20, 200, 320 } },
                    new
                    {
                        id = "uia-2", control_type_name = "Edit", role = "AXTextField", name = "餐饮", value = "Hello\nworld",
                        automation_id = "item", enabled = false, offscreen = true, selected = true, settable = true,
                        resource_backed = true, depth = 1, actions = new[] { "Focus", "Invoke" }
                    },
                    new { id = "ax-4", identifier = "cmdDuplicate:", role = "MenuItem", name = "复制", depth = 99999 }
                }
            }
        });

        Assert.True(result.Success);
        var image = Assert.Single(result.Images);
        Assert.Equal("screenshot-1", image.Id);
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, image.Bytes.ToArray());
        Assert.DoesNotContain("private", result.Text);
        Assert.DoesNotContain("bounds", result.Text);
        Assert.DoesNotContain("AQIDBA==", result.Text);
        Assert.DoesNotContain("data:image", result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("observe_window", root.GetProperty("action").GetString());
        var shot = root.GetProperty("screenshots")[0];
        Assert.Equal(image.Id, shot.GetProperty("id").GetString());
        Assert.Equal(800, shot.GetProperty("width").GetInt32());
        var tree = root.GetProperty("accessibility");
        Assert.Equal("hello", tree.GetProperty("document_text").GetString());
        Assert.Equal("uia-2 Edit", tree.GetProperty("focused_element").GetString());
        Assert.Equal("uia-0 Window \"Editor\"\n" +
            "  uia-2 Edit \"餐饮\" =Hello world [identifier=item] [disabled] [offscreen] [selected] " +
            "[settable] [resource-backed] [actions=Focus,Invoke]\n" +
            new string(' ', 80) + "ax-4 MenuItem \"复制\" [identifier=cmdDuplicate:]",
            tree.GetProperty("elements").GetString());
    }

    [Fact]
    public void PartialSequenceShowsTheFailureAndProgressWithoutExposingPrivateRefreshData()
    {
        var command = Parse("""
            {"action":"sequence","steps":[{"action":"type","text":"A"},{"action":"press_key","key":"TAB"}]}
            """);
        var result = Format(command, new
        {
            ok = true, action = "observe_window", completed_steps = 1,
            observation_id = "internal",
            screenshots = new[] { new { id = "s", url = "data:image/png;base64,AAAA" } },
            error = new { code = "input_failed", step_index = 1, outcome = "unknown", observation_id = "internal" },
            accessibility = new { available = true, elements = Array.Empty<object>() }
        });

        Assert.False(result.Success);
        Assert.Empty(result.Images);
        Assert.DoesNotContain("internal", result.Text);
        Assert.DoesNotContain("screenshots", result.Text);
        using var document = JsonDocument.Parse(result.Text);
        var root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("sequence", root.GetProperty("action").GetString());
        Assert.Equal(1, root.GetProperty("completed_steps").GetInt32());
        Assert.Equal("input_failed", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(1, root.GetProperty("error").GetProperty("step_index").GetInt32());
        Assert.True(root.GetProperty("accessibility").GetProperty("available").GetBoolean());
        Assert.False(Format(command, new { completed_steps = 1 }).Success);
        Assert.True(Format(command, new { completed_steps = 2 }).Success);
    }

    [Fact]
    public void NonVisualReceiptsKeepPublicWindowsAndHintsWithoutCopyingOtherFields()
    {
        var list = Format(Parse("""{"action":"list_apps"}"""), new
        {
            apps = new[]
            {
                new
                {
                    id = "app:x", display_name = "App", is_running = true, path = "private",
                    windows = new[] { new { id = "123", title = "Notes", app_id = "app:x" } }
                }
            }
        });
        Assert.DoesNotContain("private", list.Text);
        using var document = JsonDocument.Parse(list.Text);
        var app = document.RootElement.GetProperty("apps")[0];
        Assert.Equal("Notes", app.GetProperty("windows")[0].GetProperty("title").GetString());
        var click = Format(Parse("""{"action":"click","element_id":"uia-2"}"""), new
        {
            dispatched = true, requires_observe = true, next_action = "observe_window",
            window = new { id = "new", title = "data:image/png;base64,AQIDBA==" },
            screenshots = new[] { new { id = "s", url = "data:image/png;base64,AQIDBA==" } }
        });
        Assert.True(click.Success);
        Assert.Empty(click.Images);
        Assert.DoesNotContain("AQIDBA==", click.Text);
        Assert.Contains("\"next_action\":\"observe_window\"", click.Text);
        Assert.Contains("\"requires_observe\":true", click.Text);
    }

    [Theory]
    [InlineData("https://example.invalid/screen")]
    [InlineData("file:///not-an-image")]
    [InlineData("data:image/svg+xml;base64,AQID")]
    [InlineData("data:text/plain;base64,AQID")]
    [InlineData("data:image/jpeg;base64,")]
    [InlineData("data:image/jpeg;base64,AAAA    ")]
    [InlineData("data:image/jpeg;base64,!!!!")]
    [InlineData("data:image/png;base64,AR==")]
    public void RejectsExternalAndMalformedImageSources(string url)
    {
        var error = Assert.Throws<ComputerUseException>(() =>
            Format(Observe(), new { screenshots = new[] { new { id = "s", url } } }));
        Assert.Equal("invalid_frame", error.Code);
        Assert.Equal("invalid_frame", error.Message);
    }

    [Fact]
    public void CapsImageCountAndRejectsDuplicateTargetsAndInvalidProgress()
    {
        var frames = Enumerable.Range(0, 5).Select(i => new { id = $"s-{i}", url = "data:image/bmp;base64,AQID" }).ToArray();
        Assert.Equal(4, Format(Observe(), new { screenshots = frames[..4] }).Images.Count);
        Assert.Throws<ComputerUseException>(() => Format(Observe(), new { screenshots = frames }));
        Assert.Throws<ComputerUseException>(() => Format(Observe(), new { screenshots = new[] { frames[0], frames[0] } }));
        var sequence = Parse("""{"action":"sequence","steps":[{"action":"type","text":"a"}]}""");
        Assert.Throws<ComputerUseException>(() => Format(sequence, new { completed_steps = 2 }));
    }
}
