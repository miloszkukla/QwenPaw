using System.Text.Json;

namespace QwenPaw.Browser;

internal sealed partial class BrowserPage
{
    private async Task<BrowserResult> InteractAsync(BrowserCommand command, CancellationToken token)
    {
        while (true)
        {
            var frame = await FrameAsync(token).ConfigureAwait(false);
            int world = await WorldAsync(frame, token).ConfigureAwait(false);
            string? element = null;
            if (command.Role != null || command.Reference != null)
            {
                var ids = await ResolveIdsAsync(command, frame, token).ConfigureAwait(false);
                if (command.Action == "count") return new(new { count = ids.Length });
                if (ids.Length == 0 && command.Action == "wait_for")
                {
                    await Task.Delay(80, token).ConfigureAwait(false);
                    continue;
                }
                if (ids.Length == 0 && command.Action == "is_visible") return new(new { value = false });
                if (ids.Length != 1)
                    throw new BrowserException("The locator must identify exactly one element. Refine the name or use a snapshot ref.");
                var resolved = await SendAsync("DOM.resolveNode", new { backendNodeId = ids[0], executionContextId = world }, token);
                element = resolved.GetProperty("object").GetProperty("objectId").GetString();
            }

            JsonElement reply;
            try
            {
                reply = await CallAsync(ElementAction, world,
                    new { action = command.Action, selector = command.Selector, label = command.Label, placeholder = command.Placeholder,
                        text = command.Text, input = command.Value, resolved = element != null }, element, token).ConfigureAwait(false);
            }
            finally
            {
                if (element != null && !token.IsCancellationRequested)
                    await pipe.PostAsync("Runtime.releaseObject", new { objectId = element }, sessionId).ConfigureAwait(false);
            }
            if (reply.TryGetProperty("error", out var error))
                throw new BrowserException(error.GetString()!);
            if (reply.TryGetProperty("waiting", out _))
            {
                await Task.Delay(80, token).ConfigureAwait(false);
                continue;
            }
            if (reply.TryGetProperty("x", out var x))
                await MouseAsync(command.Action, x.GetDouble(), reply.GetProperty("y").GetDouble(), token);
            if (command.Action == "press")
                await KeyAsync(command.Key!, token).ConfigureAwait(false);
            return new(reply);
        }
    }

    private async Task MouseAsync(string action, double x, double y, CancellationToken token)
    {
        await SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, token).ConfigureAwait(false);
        if (action == "hover") return;
        for (int clickCount = 1; clickCount <= (action == "dblclick" ? 2 : 1); clickCount++)
        {
            await SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount }, token);
            await SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount }, token);
        }
    }

    private async Task KeyAsync(string key, CancellationToken token)
    {
        int code = key switch
        {
            "Enter" => 13, "Tab" => 9, "Escape" => 27, "Space" => 32, "Backspace" => 8, "Delete" => 46,
            "ArrowLeft" => 37, "ArrowUp" => 38, "ArrowRight" => 39, "ArrowDown" => 40,
            "Home" => 36, "End" => 35, "PageUp" => 33, "PageDown" => 34,
            _ => throw new BrowserException("Choose a navigation key, Enter, Space, Backspace, Delete or Escape.")
        };
        var name = key == "Space" ? " " : key;
        var text = key switch { "Enter" => "\r", "Space" => " ", _ => "" };
        await SendAsync("Input.dispatchKeyEvent",
            new { type = "keyDown", key = name, code = key, windowsVirtualKeyCode = code, text }, token);
        await SendAsync("Input.dispatchKeyEvent",
            new { type = "keyUp", key = name, code = key, windowsVirtualKeyCode = code }, token);
    }

    // Runs only in the main frame's isolated world. Page and tool strings never become source code.
    private const string ElementAction = """
        function(q) {
            const normal = x => (x || '').trim().replace(/\s+/g,' ').toLowerCase();
            const all = selector => Array.from(document.querySelectorAll(selector));
            const visible = node => {
                const rect = node.getBoundingClientRect();
                const style = getComputedStyle(node);
                return rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
            };
            const protectedField = el => {
                if (!el) return false;
                const hint = [el.name,el.id,el.placeholder,el.autocomplete,el.getAttribute('aria-label')].join(' ');
                return el.matches('input[type=password],input[type=file],input[type=hidden]') ||
                    /password|one[-_ ]?time|verification[-_ ]?code|captcha|\botp\b|\b2fa\b|\bcvv\b|\bcredit[-_ ]?card|cc-(number|csc)/i.test(hint);
            };
            let nodes;
            if (q.resolved) nodes = [this];
            else if (q.selector) {
                try { nodes = all(q.selector); }
                catch { return {error:'Invalid CSS selector.'}; }
            } else if (q.label) {
                nodes = all('input,textarea,select,button,[contenteditable=true]').filter(el =>
                    normal(el.getAttribute('aria-label')) === normal(q.label) ||
                    Array.from(el.labels || []).some(label => normal(label.innerText) === normal(q.label)));
            } else if (q.placeholder) {
                nodes = all('[placeholder]').filter(el => normal(el.placeholder) === normal(q.placeholder));
            } else {
                const matches = el => normal(el.innerText) === normal(q.text);
                nodes = all('body,body *').filter(el => matches(el) && !Array.from(el.children).some(matches));
            }
            if (q.action === 'count') return {count:nodes.length};
            if (q.action === 'wait_for' && !nodes.some(visible)) return {waiting:true};
            if (q.action === 'is_visible' && !nodes.length) return {value:false};
            if (nodes.length !== 1) return {error:'Choose a single matching element or request a fresh snapshot.'};
            const el = nodes[0];
            if (!(el instanceof Element) || !el.isConnected) return {error:'The element was removed. Refresh the snapshot.'};
            const disabled = el.matches(':disabled,[aria-disabled=true]') || !!el.closest('[inert]');
            if (q.action === 'is_visible') return {value:visible(el)};
            if (q.action === 'is_enabled') return {value:!disabled};
            if (q.action === 'wait_for') return {visible:true};
            const human = {error:'Sensitive controls require human handoff.'};
            if (protectedField(el) || protectedField(el.closest('label')?.control)) return human;
            if (!visible(el)) return {error:'The element is not visible.'};
            if (q.action === 'inner_text') return {value:(el.innerText || '').slice(0,16000)};
            if (q.action === 'input_value') return {value:String(el.value || '').slice(0,16000)};
            if (q.action === 'bounding_box') return {box:el.getBoundingClientRect().toJSON()};
            if (disabled) return {error:'The element is disabled.'};
            el.scrollIntoView({block:'center', inline:'nearest',behavior:'instant'});
            switch (q.action) {
                case 'scroll': return {scrolled:true};
                case 'focus':
                case 'press':
                    el.focus({preventScroll:true});
                    if (document.activeElement !== el || protectedField(document.activeElement))
                        return {error:'This control cannot receive focus.'};
                    return {focused:true};
                case 'blur': el.blur(); return {focused:false};
                case 'type':
                case 'fill':
                case 'clear':
                    if (el.readOnly || !(el.matches('textarea,input') || el.isContentEditable))
                        return {error:'Choose an editable text control.'};
                    if (el.matches('input') && !['text','email','tel','url','search','number'].includes(el.type))
                        return {error:'Choose a supported text field.'};
                    el.focus();
                    if (document.activeElement !== el || protectedField(el)) return human;
                    const value = q.input || '';
                    if (el.isContentEditable) el.textContent = (q.action === 'type' ? el.textContent : '') + value;
                    else el.value = (q.action === 'type' ? el.value : '') + value;
                    el.dispatchEvent(new Event('input',{bubbles:true}));
                    el.dispatchEvent(new Event('change',{bubbles:true}));
                    return {edited:true};
                case 'select_option':
                    if (!el.matches('select') || !Array.from(el.options).some(o => o.value === q.input && !o.disabled))
                        return {error:'Select an enabled option by its value.'};
                    el.value = q.input;
                    el.dispatchEvent(new Event('input',{bubbles:true}));
                    el.dispatchEvent(new Event('change',{bubbles:true}));
                    return {selected:true};
                case 'check':
                case 'uncheck':
                    if (!el.matches('input[type=checkbox],input[type=radio]') ||
                        (el.type === 'radio' && q.action === 'uncheck')) return {error:'Choose a checkbox or check a radio button.'};
                    if (el.checked === (q.action === 'check')) return {unchanged:true};
                    break;
            }
            const rect = el.getBoundingClientRect();
            const x = (Math.max(0,rect.left) + Math.min(innerWidth,rect.right)) / 2;
            const y = (Math.max(0,rect.top) + Math.min(innerHeight,rect.bottom)) / 2;
            const hit = document.elementFromPoint(x,y);
            if (!hit || !el.contains(hit)) return {error:'Another element obscures this control.'};
            if (protectedField(hit) || protectedField(hit.closest('label')?.control)) return human;
            return {x,y};
        }
        """;
}
