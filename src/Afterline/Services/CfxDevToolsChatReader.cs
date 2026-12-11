using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Afterline.Models;

namespace Afterline.Services;

internal sealed record ObservedChatSnapshot(
    IReadOnlyList<CapturedChatLine> Lines,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<CapturedChatLine>? AddedLines = null,
    bool IsBaseline = false,
    long ReaderGeneration = 0,
    bool IsChatSurfaceUnavailable = false);

// One chat layout: the element that holds the chat lines, and a selector,
// relative to that element, that matches one element per line.
internal sealed record ChatLayout(string Container, string Rows);

// Reads the chat shown in the local CitizenFX NUI through the game's local
// DevTools endpoint. FiveM and RedM share this NUI stack.
public sealed class CfxDevToolsChatReader : IAsyncDisposable
{
    private static readonly Uri TargetsUri = new("http://127.0.0.1:13172/json");
    private const string RootUiUrl = "nui://game/ui/root.html";
    private const string NuiFramePrefix = "https://cfx-nui-";
    private const string ClientFramePrefix = "https://cfx-nui-client/";
    private const string ChatFramePrefix = "https://cfx-nui-chat/";
    private const string ChatChangedBinding = "afterlineChatChanged";
    private const string HelpersPlaceholder = "__AFTERLINE_CHAT_HELPERS__";
    private const string LayoutsPlaceholder = "__AFTERLINE_CHAT_LAYOUTS__";
    private static readonly TimeSpan FrameSearchInterval = TimeSpan.FromSeconds(15);

    // Chat layouts tried in order. A layout wins when its container exists and
    // holds at least one line; the first entry is the layout Afterline has
    // always read, so existing FiveM servers behave exactly as before.
    internal static readonly IReadOnlyList<ChatLayout> KnownLayouts = new[]
    {
        new ChatLayout(".chat__messages", ":scope > li"),
        new ChatLayout(".chat-messages", ".msg"),
        new ChatLayout(".chat-messages", ".message"),
        new ChatLayout("#messages", ".msg")
    };

    // Page-side helpers shared by every chat script. Layouts arrive as a JSON
    // array, so selector text can never break out of a string literal.
    private const string ChatLayoutHelpers =
        "function afterlineChatRows(container,layout){try{return Array.from(container.querySelectorAll(layout.Rows));}catch(_){return [];}}" +
        "function afterlineIsDirectRows(layout){return !!layout&&layout.Rows.lastIndexOf(':scope >',0)===0;}" +
        "function afterlineChildSelector(layout){return layout.Rows.replace(/^:scope\\s*>\\s*/,'');}" +
        "function afterlineMatches(node,selector){try{return node.matches(selector);}catch(_){return false;}}" +
        "function afterlineFindChat(layouts){var fallback=null;for(var i=0;i<layouts.length;i++){var container=null;try{container=document.querySelector(layouts[i].Container);}catch(_){continue;}if(!container)continue;var rows=afterlineChatRows(container,layouts[i]);if(rows.length)return {container:container,layout:layouts[i],index:i,rows:rows};if(!fallback)fallback={container:container,layout:layouts[i],index:i,rows:[]};}return fallback||{container:null,layout:null,index:-1,rows:[]};}";

    private const string ReadChatExpressionTemplate = """
        JSON.stringify((function(){
          __AFTERLINE_CHAT_HELPERS__
          function readColor(node){
            try {
              var element=node.nodeType===1?node:node.parentElement;
              var computed=window.getComputedStyle(element);
              var value=computed.color||'';
              var values=value.match(/[\d.]+/g)||[];
              var italic=computed.fontStyle==='italic'||computed.fontStyle==='oblique';
              if(values.length<3) return {Red:255,Green:255,Blue:255,Alpha:255,Italic:italic};
              return {
                Red:Math.max(0,Math.min(255,Math.round(Number(values[0])))),
                Green:Math.max(0,Math.min(255,Math.round(Number(values[1])))),
                Blue:Math.max(0,Math.min(255,Math.round(Number(values[2])))),
                Alpha:values.length>3?Math.max(0,Math.min(255,Math.round(Number(values[3])*255))):255,
                Italic:italic
              };
            } catch (_) {
              return {Red:255,Green:255,Blue:255,Alpha:255,Italic:false};
            }
          }
          function readPseudoColor(node,pseudo){
            try {
              var computed=window.getComputedStyle(node,pseudo);
              var value=computed.color||'';
              var values=value.match(/[\d.]+/g)||[];
              var italic=computed.fontStyle==='italic'||computed.fontStyle==='oblique';
              if(values.length<3) return {Red:168,Green:178,Blue:190,Alpha:255,Italic:italic};
              return {
                Red:Math.max(0,Math.min(255,Math.round(Number(values[0])))),
                Green:Math.max(0,Math.min(255,Math.round(Number(values[1])))),
                Blue:Math.max(0,Math.min(255,Math.round(Number(values[2])))),
                Alpha:values.length>3?Math.max(0,Math.min(255,Math.round(Number(values[3])*255))):255,
                Italic:italic
              };
            } catch (_) {
              return {Red:168,Green:178,Blue:190,Alpha:255,Italic:false};
            }
          }
          function hiddenTimestamp(row){
            var nodes=[row].concat(Array.from(row.querySelectorAll('*')));
            var pattern=/\b\d{1,2}:\d{2}:\d{2}\b/;
            function timestampFromValue(value){
              value=String(value||'').trim();
              var formatted=value.match(pattern);
              if(formatted) return formatted[0];
              // Some chat resources retain the event clock as an epoch on
              // data-time/data-timestamp rather than rendering it. Restrict
              // this conversion to plausible Unix seconds/milliseconds so a
              // player ID or arbitrary numeric message can never be treated
              // as a clock.
              if(!/^\d{10,13}$/.test(value)) return null;
              var epoch=Number(value);
              if(value.length===10) epoch*=1000;
              var date=new Date(epoch);
              if(isNaN(date.getTime()) || date.getUTCFullYear()<2020 || date.getUTCFullYear()>2100) return null;
              return String(date.getHours()).padStart(2,'0')+':' +
                String(date.getMinutes()).padStart(2,'0')+':' +
                String(date.getSeconds()).padStart(2,'0');
            }
            for(var i=0;i<nodes.length;i++){
              var node=nodes[i];
              var attributes=Array.from(node.attributes||[]);
              for(var j=0;j<attributes.length;j++){
                var attributeName=String(attributes[j].name||'').toLowerCase();
                var attributeValue=String(attributes[j].value||'');
                var attributeMatch=timestampFromValue(attributeValue);
                if(attributeMatch &&
                  (pattern.test(attributeValue) || /(?:time|timestamp|\bts\b|created|sent)/.test(attributeName)))
                  return {value:attributeMatch,color:readColor(node)};
              }
              var before=String(window.getComputedStyle(node,'::before').content||'');
              var beforeMatch=timestampFromValue(before);
              if(beforeMatch) return {value:beforeMatch,color:readPseudoColor(node,'::before')};
              var after=String(window.getComputedStyle(node,'::after').content||'');
              var afterMatch=timestampFromValue(after);
              if(afterMatch) return {value:afterMatch,color:readPseudoColor(node,'::after')};
            }
            return null;
          }
          function sameColor(left,right){
            return left.Red===right.Red&&left.Green===right.Green&&left.Blue===right.Blue&&
              left.Alpha===right.Alpha&&left.Italic===right.Italic;
          }
          function readRow(row){
            var chunks=[];
            function add(value,color){ if(value) chunks.push({text:value,color:color}); }
            function walk(node){
              if(node.nodeType===3){ add(node.nodeValue||'',readColor(node)); return; }
              if(node.nodeType!==1) return;
              var tag=(node.tagName||'').toUpperCase();
              if(tag==='SCRIPT'||tag==='STYLE'||tag==='NOSCRIPT') return;
              var computed=window.getComputedStyle(node);
              if(computed.display==='none'||computed.visibility==='hidden') return;
              if(tag==='BR'){ add(' ',readColor(node)); return; }
              var block=computed.display==='block'||computed.display==='flex'||computed.display==='grid'||
                computed.display==='list-item'||computed.display==='table-row';
              if(block&&chunks.length) add(' ',readColor(node));
              Array.prototype.forEach.call(node.childNodes,walk);
              if(block&&chunks.length) add(' ',readColor(node));
            }
            walk(row);
            var text='';
            var runs=[];
            var pendingSpace=false;
            function append(value,color){
              if(!value) return;
              var start=text.length;
              text+=value;
              var previous=runs.length?runs[runs.length-1]:null;
              if(previous&&previous.Start+previous.Length===start&&sameColor(previous,color)){
                previous.Length+=value.length;
              } else {
                runs.push({Start:start,Length:value.length,Red:color.Red,Green:color.Green,Blue:color.Blue,Alpha:color.Alpha,Italic:color.Italic});
              }
            }
            chunks.forEach(function(chunk){
              for(var i=0;i<chunk.text.length;i++){
                var character=chunk.text.charAt(i);
                if(/\s/.test(character)){
                  if(text.length) pendingSpace=true;
                  continue;
                }
                if(pendingSpace&&text.length) append(' ',chunk.color);
                pendingSpace=false;
                append(character,chunk.color);
              }
            });
            var legacyText=(row.innerText||'').replace(/\s+/g,' ').trim();
            var result=text===legacyText
              ? {Text:text,ColorRuns:runs}
              : {Text:legacyText,ColorRuns:[]};
            if(!/^\[\d{1,2}:\d{2}:\d{2}\]/.test(result.Text)){
              var hidden=hiddenTimestamp(row);
              if(hidden){
                var prefix='['+hidden.value+'] ';
                result.ColorRuns=result.ColorRuns.map(function(run){
                  run.Start+=prefix.length;
                  return run;
                });
                result.ColorRuns.unshift({Start:0,Length:prefix.length,Red:hidden.color.Red,Green:hidden.color.Green,Blue:hidden.color.Blue,Alpha:hidden.color.Alpha,Italic:hidden.color.Italic});
                result.Text=prefix+result.Text;
              }
            }
            return result;
          }
          // Reuse the exact row decoder for observer-delivered additions.
          // It retains timestamps rendered through data attributes/pseudo
          // elements and captures colour runs without re-reading a viewport.
          window.__afterlineReadChatRow=readRow;
          return afterlineFindChat(__AFTERLINE_CHAT_LAYOUTS__).rows
            .map(readRow)
            .filter(function(line){return line.Text.length>0;});
        })())
        """;

    private const string InstallChatObserverTemplate =
        "(function(){" + HelpersPlaceholder +
        "var binding=window['" + ChatChangedBinding + "'];" +
        "if(typeof binding!=='function') return false;" +
        "var previous=window.__afterlineChatObserver;" +
        "if(previous){previous.disposed=true;try{previous.chatObserver&&previous.chatObserver.disconnect();}catch(_){}try{previous.rootObserver&&previous.rootObserver.disconnect();}catch(_){}try{previous.messageHandler&&window.removeEventListener('message',previous.messageHandler,true);}catch(_){}}" +
        "var state={chat:null,chatObserver:null,rootObserver:null,messageHandler:null,frame:0,knownRows:null,pendingRows:[],isBaseline:false,unavailableReported:false,layout:null,layoutIndex:-1,hasRows:false,attachFrame:0,disposed:false};" +
        // Chat timestamps are only useful at the point a row arrives. Do not
        // debounce a busy scene: one animation frame lets FiveM finish the DOM
        // write while preserving the earliest practical observation time.
        "function readAddedRow(row){try{var reader=window.__afterlineReadChatRow;if(typeof reader==='function'){var parsed=reader(row);if(parsed&&parsed.Text)return parsed;}}catch(_){}var text=(row&&row.innerText?row.innerText:'').replace(/\\s+/g,' ').trim();return text?{Text:text,ColorRuns:[]}:null;}" +
        // If a new row arrives between attach and its first animation frame,
        // emit it as an event instead of silently absorbing it into a viewport
        // baseline. A player can scroll that viewport, but the mutation itself
        // is authoritative that this row just appeared.
        "function emit(){state.frame=0;if(state.disposed)return;try{var baseline=state.isBaseline&&state.pendingRows.length===0;var lines=baseline?" + ReadChatExpressionTemplate + ":[];var added=[];if(!baseline){state.pendingRows.forEach(function(row){var line=readAddedRow(row);if(line)added.push(line);});}state.pendingRows=[];state.isBaseline=false;binding(JSON.stringify({ObservedAtUnixMilliseconds:Date.now(),LinesJson:lines,AddedLinesJson:JSON.stringify(added),IsBaseline:baseline}));}catch(_){}}" +
        "function schedule(){if(!state.frame)state.frame=requestAnimationFrame(emit);}" +
        // Watch the first layout whose container holds chat lines.
        // Direct-child layouts (the FiveM default) behave exactly as before:
        // only new matching children of the container count. Descendant
        // layouts observe the subtree; only rows after the last row already
        // seen count as new, so a UI that re-renders earlier rows doesn't
        // resend them, and a full re-render becomes a fresh baseline.
        "function rowAdded(node){if(state.knownRows.has(node))return;state.knownRows.add(node);state.hasRows=true;if(state.pendingRows.indexOf(node)<0)state.pendingRows.push(node);}" +
        "function onChatMutation(records){if(state.disposed)return;" +
        "if(afterlineIsDirectRows(state.layout)){var child=afterlineChildSelector(state.layout);records.forEach(function(record){if(record.type!=='childList'||record.target!==state.chat)return;Array.from(record.addedNodes).forEach(function(node){if(!node||node.nodeType!==1||!afterlineMatches(node,child))return;rowAdded(node);});});}" +
        "else{if(!records.some(function(record){return record.type==='childList'&&Array.prototype.some.call(record.addedNodes,function(node){return node&&node.nodeType===1;});}))return;" +
        "var current=afterlineChatRows(state.chat,state.layout);var lastKnown=-1;for(var i=current.length-1;i>=0;i--){if(state.knownRows.has(current[i])){lastKnown=i;break;}}" +
        "if(lastKnown<0&&state.hasRows&&current.length>1){current.forEach(function(node){state.knownRows.add(node);});state.pendingRows=[];state.isBaseline=true;schedule();return;}" +
        "current.forEach(function(node,index){if(state.knownRows.has(node))return;if(index<lastKnown){state.knownRows.add(node);return;}rowAdded(node);});}" +
        "if(state.pendingRows.length)schedule();}" +
        "function attach(){if(state.disposed)return;var current=state.chat;if(current&&current.isConnected&&state.hasRows)return;var found=afterlineFindChat(" + LayoutsPlaceholder + ");var chat=found.container;if(chat===state.chat&&found.index===state.layoutIndex){if(chat&&found.rows.length)state.hasRows=true;return;}if(state.chatObserver)state.chatObserver.disconnect();state.chat=chat;state.layout=found.layout;state.layoutIndex=found.index;state.hasRows=found.rows.length>0;state.chatObserver=null;state.pendingRows=[];state.knownRows=new WeakSet();if(!chat){if(!state.unavailableReported){state.unavailableReported=true;binding(JSON.stringify({ObservedAtUnixMilliseconds:Date.now(),LinesJson:'[]',IsChatSurfaceUnavailable:true}));}return;}state.unavailableReported=false;found.rows.forEach(function(node){state.knownRows.add(node);});state.isBaseline=true;state.chatObserver=new MutationObserver(onChatMutation);state.chatObserver.observe(chat,{childList:true,subtree:!afterlineIsDirectRows(state.layout)});schedule();}" +
        // Page-wide DOM changes only matter while no chat with lines is
        // attached; re-check at most once per animation frame.
        "function queueAttach(){if(state.disposed||(state.chat&&state.chat.isConnected&&state.hasRows))return;if(!state.attachFrame)state.attachFrame=requestAnimationFrame(function(){state.attachFrame=0;attach();});}" +
        "state.rootObserver=new MutationObserver(queueAttach);state.rootObserver.observe(document.documentElement,{childList:true,subtree:true});" +
        "window.__afterlineChatObserver=state;attach();return true;" +
        "})()";

    private const string LegacyReadChatExpressionTemplate =
        "JSON.stringify((function(){" + HelpersPlaceholder +
        "return afterlineFindChat(" + LayoutsPlaceholder + ").rows" +
        ".map(function(el){return (el.innerText || '').replace(/\\s+/g,' ').trim();})" +
        ".filter(function(x){return x.length > 0;});})())";

    // Reports which layout matches in the evaluated frame, and which layouts
    // the page rejects as invalid CSS.
    private const string ProbeChatExpressionTemplate =
        "JSON.stringify((function(){" + HelpersPlaceholder +
        "var layouts=" + LayoutsPlaceholder + ";var invalid=[];" +
        "layouts.forEach(function(layout){try{document.querySelector(layout.Container);document.createElement('div').querySelector(layout.Rows);}catch(_){invalid.push(layout.Container+' | '+layout.Rows);}});" +
        "var found=afterlineFindChat(layouts);return {Index:found.index,RowCount:found.rows.length,Invalid:invalid};})())";

    // Prefer FiveM's documented loading-screen handover data when it is exposed
    // in the evaluated NUI page. For already-connected sessions, keep only the
    // root `serverAddress` endpoint as a compatibility fallback. Friendly names
    // are resolved from documented handover fields or normal server info endpoints.
    private const string ReadServerStateExpression =
        "JSON.stringify((function(){" +
        "var h=(typeof window==='object'&&window&&typeof window.nuiHandoverData==='object'&&window.nuiHandoverData)?window.nuiHandoverData:{};" +
        "var d=(typeof h.serverAddress==='string')?h.serverAddress:'';" +
        "var a=(typeof serverAddress==='string')?serverAddress:'';" +
        "return {address:(d||a),name:(h.serverName||h.projectName||h.hostname||'')};" +
        "})())";

    // Since CitizenFX's October 2026 NUI changes, the root page no longer keeps a
    // `serverAddress` global. The client still writes the connected address
    // into `nuiHandoverData.serverAddress` of the frame named "loadingScreen",
    // in that frame's own page context, so it is read there while it exists.
    private const string LoadingScreenFrameName = "loadingScreen";
    private const string ReadHandoverAddressExpression =
        "(function(){try{var h=window.nuiHandoverData;return (h&&typeof h.serverAddress==='string')?h.serverAddress:'';}catch(_){return '';}})()";
    private static readonly TimeSpan AddressSearchInterval = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions ServerHintJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] ServerVariableNameProperties =
    {
        "sv_projectName",
        "sv_hostname",
        "serverName"
    };

    private static readonly string[] ServerRootNameProperties =
    {
        "serverName",
        "hostname",
        "name"
    };

    private static readonly string[] ServerTimeZoneProperties =
    {
        "sv_timezone",
        "server_timezone",
        "serverTimeZone",
        "timezone",
        "timeZone",
        "tz",
        "utc_offset",
        "utcOffset"
    };

    private static readonly JsonElement EmptyResult = CreateEmptyResult();

    private readonly Func<string?> _customRowSelector;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, int> _frameContexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reportedInvalidLayouts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Channel<ObservedChatSnapshot> _observedSnapshots = Channel.CreateUnbounded<ObservedChatSnapshot>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Dictionary<string, string> _resolvedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServerTimeZoneHint> _resolvedTimeZones = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] _receiveBuffer = new byte[8192];
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _connectionCts;
    private Task? _receivePump;
    private int _contextId;
    private int _requestId;
    private ServerSessionInfo _currentServer = ServerSessionInfo.Unknown;
    private string? _lastResolutionAddress;
    private DateTime _lastResolutionAttemptUtc = DateTime.MinValue;
    private string? _lastTimeZoneResolutionAddress;
    private DateTime _lastTimeZoneResolutionAttemptUtc = DateTime.MinValue;
    private bool _exactColorFallbackLogged;
    private bool _observerFallbackLogged;
    private string? _lastTargetDiagnosticSignature;
    private string? _lastFrameDiagnosticSignature;
    private bool _missingServerHintLogged;
    // frameId -> id of that frame's default (page) execution context, from
    // Runtime.executionContextCreated events.
    private readonly ConcurrentDictionary<string, int> _defaultContexts = new(StringComparer.Ordinal);
    // The last server address seen in the loading screen. It survives reader
    // resets (the loading screen closes once you're in) and is cleared when
    // the game closes or a different address appears.
    private volatile string? _handoverAddress;
    private DateTime _lastAddressSearchUtc = DateTime.MinValue;
    private bool _chatWithoutAddress;
    private DateTime _lastChatWithoutAddressCheckUtc = DateTime.MinValue;
    private bool _unknownAddressCaptureLogged;
    private bool _multipleRootTargetsLogged;
    private bool _eventCaptureAvailable;
    private string[] _lastExactVisibleText = Array.Empty<string>();
    private long _readerGeneration;
    // Layouts and the scripts built from them, swapped as one object so
    // concurrent callers never mix scripts from different settings.
    private volatile ChatScripts? _scripts;
    private volatile bool _reconnectRequested;
    private string? _frameId;
    private string? _loggedLayoutSignature;
    private DateTime _lastFrameSearchUtc = DateTime.MinValue;

    public ServerSessionInfo CurrentServer => _currentServer;

    public CfxDevToolsChatReader(Func<string?>? customRowSelector = null)
    {
        _customRowSelector = customRowSelector ?? (() => null);
        UpdateLayouts();
        var handler = new HttpClientHandler { UseProxy = false };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
    }

    public async Task<IReadOnlyList<CapturedChatLine>> ReadVisibleLinesAsync(CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken);
        await RefreshServerInfoAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(_currentServer.Address) && !_chatWithoutAddress)
            throw new IOException("The game is running but is not currently connected to a server.");

        try
        {
            string? json = await EvaluateChatExpressionAsync(
                Scripts.Read,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(json))
            {
                CapturedChatLine[] lines = JsonSerializer.Deserialize<CapturedChatLine[]>(json)
                    ?? Array.Empty<CapturedChatLine>();
                lines = await StabilizeNewChatRowsAsync(lines, cancellationToken);
                _exactColorFallbackLogged = false;
                if (lines.Length == 0)
                    await CheckOtherFramesForChatAsync(cancellationToken);
                return lines
                    .Where(line => !string.IsNullOrWhiteSpace(line.Text))
                    .Select(NormalizeCapturedLine)
                    .ToArray();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_exactColorFallbackLogged)
            {
                _exactColorFallbackLogged = true;
                DiagnosticLogger.Error(
                    "Exact-color extraction failed; falling back to plain chat capture.",
                    ex);
            }
        }

        string? legacyJson = await EvaluateChatExpressionAsync(
            Scripts.Legacy,
            cancellationToken);
        string[] legacyLines = string.IsNullOrWhiteSpace(legacyJson)
            ? Array.Empty<string>()
            : JsonSerializer.Deserialize<string[]>(legacyJson) ?? Array.Empty<string>();
        return legacyLines
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => new CapturedChatLine(line.Trim()))
            .ToArray();
    }

    internal async Task<ObservedChatSnapshot?> WaitForVisibleLinesChangedAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken);
        // EnsureConnected installs the observer before a server read. Without
        // this refresh a healthy observer was incorrectly ignored until a
        // manual Parse current chat call populated CurrentServer.
        await RefreshServerInfoAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(_currentServer.Address) && !_chatWithoutAddress)
            return null;

        if (!_eventCaptureAvailable)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            ObservedChatSnapshot snapshot = await _observedSnapshots.Reader.ReadAsync(linked.Token);
            CapturedChatLine[] normalized = snapshot.Lines
                .Where(line => !string.IsNullOrWhiteSpace(line.Text))
                .Select(NormalizeCapturedLine)
                .ToArray();
            CapturedChatLine[] added = snapshot.AddedLines?
                .Where(line => !string.IsNullOrWhiteSpace(line.Text))
                .Select(NormalizeCapturedLine)
                .ToArray() ?? Array.Empty<CapturedChatLine>();
            _lastExactVisibleText = normalized.Select(line => line.Text).ToArray();
            return new ObservedChatSnapshot(
                normalized,
                snapshot.ObservedAtUtc,
                added,
                snapshot.IsBaseline,
                snapshot.ReaderGeneration,
                snapshot.IsChatSurfaceUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<CapturedChatLine[]> StabilizeNewChatRowsAsync(
        CapturedChatLine[] initial,
        CancellationToken cancellationToken)
    {
        CapturedChatLine[] current = initial;
        string[] text = current.Select(line => line.Text ?? string.Empty).ToArray();
        bool visibleTextChanged = !_lastExactVisibleText.SequenceEqual(text, StringComparer.Ordinal);

        if (visibleTextChanged && ContainsFlattenedLeadingAction(current))
        {
            // Prioritize the first observed row for timestamp fidelity. Only a
            // visibly flattened action is worth a short color-stabilization
            // retry; ordinary new chat no longer waits for style passes.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
                string? retryJson = await EvaluateChatExpressionAsync(
                    Scripts.Read,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(retryJson)) break;

                CapturedChatLine[] retry = JsonSerializer.Deserialize<CapturedChatLine[]>(retryJson)
                    ?? Array.Empty<CapturedChatLine>();
                if (retry.Length == 0) break;

                current = retry;
                text = current.Select(line => line.Text ?? string.Empty).ToArray();
                if (!ContainsFlattenedLeadingAction(current))
                    break;
            }
        }

        _lastExactVisibleText = text;
        return current;
    }

    internal static bool ContainsFlattenedLeadingAction(IEnumerable<CapturedChatLine> lines)
    {
        foreach (CapturedChatLine line in lines)
        {
            string text = line.Text ?? string.Empty;
            int bodyStart = 0;
            if (text.Length > 10 && text[0] == '[')
            {
                int closing = text.IndexOf(']');
                if (closing >= 0)
                {
                    bodyStart = closing + 1;
                    while (bodyStart < text.Length && char.IsWhiteSpace(text[bodyStart]))
                        bodyStart++;
                }
            }

            if (bodyStart >= text.Length || text[bodyStart] != '*') continue;
            IReadOnlyList<ChatColorRun> runs = ChatColorData.SliceRuns(
                text,
                line.ColorRuns,
                bodyStart,
                text.Length - bodyStart);
            if (runs.Count == 0 || !ChatColorData.HasCompleteCoverage(text[bodyStart..], runs))
                continue;

            if (runs.All(run =>
                    run.Alpha >= 128 &&
                    run.Red >= 135 &&
                    run.Blue >= 145 &&
                    run.Red - run.Green >= 15 &&
                    run.Blue - run.Green >= 20))
                return true;
        }

        return false;
    }

    private static CapturedChatLine NormalizeCapturedLine(CapturedChatLine line)
    {
        string source = line.Text ?? string.Empty;
        string text = source.Trim();
        int start = source.IndexOf(text, StringComparison.Ordinal);
        IReadOnlyList<ChatColorRun> runs = ChatColorData.SliceRuns(
            source,
            line.ColorRuns,
            Math.Max(0, start),
            text.Length);
        runs = ChatColorReliabilityService.EnsureExpectedAccents(text, runs);
        return new CapturedChatLine(text, runs);
    }

    // Custom layout first (when set), then the known layouts, without duplicates.
    internal static IReadOnlyList<ChatLayout> BuildLayouts(string? customSelector)
    {
        var layouts = new List<ChatLayout>(KnownLayouts.Count + 1);
        ChatLayout? custom = ParseCustomLayout(customSelector);
        if (custom is not null) layouts.Add(custom);
        foreach (ChatLayout known in KnownLayouts)
        {
            if (!layouts.Contains(known))
                layouts.Add(known);
        }
        return layouts;
    }

    // "container > line" splits at the last top-level child combinator; the
    // line part matches direct children of the container. Without a ">", the
    // value is a selector for the lines themselves, matched anywhere on the
    // page.
    internal static ChatLayout? ParseCustomLayout(string? value)
    {
        string? text = NullIfBlank(value);
        if (text is null) return null;

        int split = FindLastTopLevelChildCombinator(text);
        if (split > 0 && split < text.Length - 1)
        {
            string container = text[..split].Trim();
            string rows = text[(split + 1)..].Trim();
            if (container.Length > 0 && rows.Length > 0)
                return new ChatLayout(container, ":scope > " + rows);
        }

        return new ChatLayout(":root", text);
    }

    private static int FindLastTopLevelChildCombinator(string selector)
    {
        int depth = 0;
        int last = -1;
        char quote = '\0';
        for (int i = 0; i < selector.Length; i++)
        {
            char c = selector[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }

            if (c == '"' || c == '\'') quote = c;
            else if (c == '[' || c == '(') depth++;
            else if ((c == ']' || c == ')') && depth > 0) depth--;
            else if (c == '>' && depth == 0) last = i;
        }
        return last;
    }

    internal static string BuildChatScript(string template, IReadOnlyList<ChatLayout> layouts)
        => template
            .Replace(HelpersPlaceholder, ChatLayoutHelpers, StringComparison.Ordinal)
            .Replace(LayoutsPlaceholder, JsonSerializer.Serialize(layouts), StringComparison.Ordinal);

    internal static string BuildReadExpression(IReadOnlyList<ChatLayout> layouts)
        => BuildChatScript(ReadChatExpressionTemplate, layouts);

    internal static string BuildObserverExpression(IReadOnlyList<ChatLayout> layouts)
        => BuildChatScript(InstallChatObserverTemplate, layouts);

    // Rebuilds the page scripts when the custom selector setting changes.
    // Returns true when the layouts differ from the ones last used.
    private bool UpdateLayouts()
    {
        string? custom;
        try { custom = NullIfBlank(_customRowSelector()); }
        catch { custom = null; }

        string key = custom ?? string.Empty;
        ChatScripts? current = _scripts;
        if (current is not null && string.Equals(key, current.Key, StringComparison.Ordinal)) return false;

        IReadOnlyList<ChatLayout> layouts = BuildLayouts(custom);
        _scripts = new ChatScripts(
            key,
            layouts,
            BuildReadExpression(layouts),
            BuildChatScript(LegacyReadChatExpressionTemplate, layouts),
            BuildObserverExpression(layouts),
            BuildChatScript(ProbeChatExpressionTemplate, layouts));
        _loggedLayoutSignature = null;
        return current is not null;
    }

    private ChatScripts Scripts => _scripts ?? throw new InvalidOperationException("Chat scripts were not built.");

    private sealed record ChatScripts(
        string Key,
        IReadOnlyList<ChatLayout> Layouts,
        string Read,
        string Legacy,
        string Observer,
        string Probe);

    // Probes the NUI frames in preference order. A frame whose chat already
    // shows lines wins; otherwise the first frame with an (empty) chat
    // container; otherwise the first usable frame. A server that keeps the
    // default chat loaded but empty next to its own chat UI therefore still
    // gets its real chat read.
    private async Task<(string FrameId, int ContextId, ChatProbeResult? Probe)> PickChatFrameAsync(
        IReadOnlyList<string> frameIds,
        CancellationToken cancellationToken)
    {
        (string FrameId, int ContextId, ChatProbeResult? Probe)? first = null;
        (string FrameId, int ContextId, ChatProbeResult? Probe)? emptyChat = null;
        foreach (string frameId in frameIds)
        {
            int contextId;
            try
            {
                contextId = await GetFrameContextAsync(frameId, cancellationToken);
            }
            catch (IOException)
            {
                continue;
            }

            ChatProbeResult? probe = await TryProbeAsync(contextId, cancellationToken);
            first ??= (frameId, contextId, probe);
            if (probe is { HasLines: true })
                return (frameId, contextId, probe);
            if (probe is { HasChat: true })
                emptyChat ??= (frameId, contextId, probe);
        }

        return emptyChat ?? first ?? throw new IOException("Game chat execution context is unavailable.");
    }

    // While the current frame shows no chat, look for a known layout in the
    // other NUI frames (custom chat resources run in their own frame) and
    // reconnect to it. Rate-limited so an empty chat doesn't cause constant
    // scanning.
    private async Task CheckOtherFramesForChatAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastFrameSearchUtc < FrameSearchInterval) return;
        _lastFrameSearchUtc = DateTime.UtcNow;

        ChatProbeResult? current = await TryProbeAsync(_contextId, cancellationToken);
        NoteProbe(current);
        if (current is { HasLines: true }) return;
        bool currentHasChat = current is { HasChat: true };

        JsonElement frameTree = await RequestAsync("Page.getFrameTree", new { }, cancellationToken);
        foreach (string frameId in CollectNuiFrameIds(frameTree))
        {
            if (string.Equals(frameId, _frameId, StringComparison.Ordinal)) continue;

            int contextId;
            try
            {
                contextId = await GetFrameContextAsync(frameId, cancellationToken);
            }
            catch (IOException)
            {
                continue;
            }

            ChatProbeResult? probe = await TryProbeAsync(contextId, cancellationToken);
            if (probe is null)
            {
                // The frame navigated or was removed; its context is stale.
                _frameContexts.TryRemove(frameId, out _);
                continue;
            }

            // Move when another frame shows chat lines, or when the current
            // frame has no chat container at all and another frame has one.
            if (probe.HasLines || (probe.HasChat && !currentHasChat))
            {
                DiagnosticLogger.Info($"Chat found in another NUI frame ({frameId}); reconnecting to it.");
                _reconnectRequested = true;
                return;
            }
        }
    }

    private async Task<int> GetFrameContextAsync(string frameId, CancellationToken cancellationToken)
    {
        if (_frameContexts.TryGetValue(frameId, out int cached)) return cached;

        JsonElement isolatedWorld = await RequestAsync("Page.createIsolatedWorld", new
        {
            frameId,
            worldName = "afterline-reader",
            grantUniveralAccess = false
        }, cancellationToken);

        if (!isolatedWorld.TryGetProperty("executionContextId", out JsonElement context))
            throw new IOException("Game chat execution context is unavailable.");

        int contextId = context.GetInt32();
        _frameContexts[frameId] = contextId;
        return contextId;
    }

    private async Task<ChatProbeResult?> TryProbeAsync(int contextId, CancellationToken cancellationToken)
    {
        ChatScripts scripts = Scripts;
        try
        {
            JsonElement result = await RequestAsync("Runtime.evaluate", new
            {
                expression = scripts.Probe,
                contextId,
                returnByValue = true
            }, cancellationToken);

            if (!result.TryGetProperty("result", out JsonElement runtimeResult) ||
                !runtimeResult.TryGetProperty("value", out JsonElement value) ||
                value.ValueKind != JsonValueKind.String)
                return null;

            ChatProbeResult? probe = JsonSerializer.Deserialize<ChatProbeResult>(value.GetString()!);
            if (probe is not null) probe.Layouts = scripts.Layouts;
            return probe;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private void NoteProbe(ChatProbeResult? probe)
    {
        if (probe is null) return;

        foreach (string invalid in probe.Invalid ?? Array.Empty<string>())
        {
            if (_reportedInvalidLayouts.TryAdd(invalid, 0))
                DiagnosticLogger.Warn($"Chat selector rejected by the page as invalid CSS: {invalid}");
        }

        IReadOnlyList<ChatLayout> layouts = probe.Layouts ?? Scripts.Layouts;
        if (probe.Index < 0 || probe.Index >= layouts.Count) return;

        ChatLayout layout = layouts[probe.Index];
        string signature = $"{layout.Container} | {layout.Rows} | {_frameId}";
        if (string.Equals(signature, _loggedLayoutSignature, StringComparison.Ordinal)) return;

        _loggedLayoutSignature = signature;
        DiagnosticLogger.Info(
            $"Reading chat with container \"{layout.Container}\" and lines \"{layout.Rows}\" in NUI frame {_frameId ?? "(unknown)"}.");
    }

    private async Task<string?> EvaluateChatExpressionAsync(
        string expression,
        CancellationToken cancellationToken)
    {
        JsonElement result = await RequestAsync("Runtime.evaluate", new
        {
            expression,
            contextId = _contextId,
            returnByValue = true
        }, cancellationToken);

        if (!result.TryGetProperty("result", out JsonElement runtimeResult) ||
            !runtimeResult.TryGetProperty("value", out JsonElement valueElement))
            return null;

        return valueElement.GetString();
    }

    public async Task ResetAsync()
    {
        CancellationTokenSource? connectionCts = Interlocked.Exchange(ref _connectionCts, null);
        Task? receivePump = Interlocked.Exchange(ref _receivePump, null);
        ClientWebSocket? socket = Interlocked.Exchange(ref _socket, null);
        connectionCts?.Cancel();
        if (socket is not null)
        {
            try
            {
                // This is a recovery path. A graceful close can itself wait on
                // the unresponsive DevTools endpoint that prompted the reset.
                socket.Abort();
            }
            catch { }
            finally
            {
                socket.Dispose();
            }
        }

        if (receivePump is not null)
        {
            try { await receivePump; }
            catch { }
        }
        connectionCts?.Dispose();

        var resetException = new IOException("Game DevTools connection was reset.");
        foreach ((int id, TaskCompletionSource<JsonElement> completion) in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(id, out _))
                completion.TrySetException(resetException);
        }
        while (_observedSnapshots.Reader.TryRead(out _)) { }

        _contextId = 0;
        _requestId = 0;
        _frameId = null;
        _frameContexts.Clear();
        _defaultContexts.Clear();
        _lastAddressSearchUtc = DateTime.MinValue;
        _chatWithoutAddress = false;
        _currentServer = ServerSessionInfo.Unknown;
        _lastResolutionAddress = null;
        _lastResolutionAttemptUtc = DateTime.MinValue;
        _lastTimeZoneResolutionAddress = null;
        _lastTimeZoneResolutionAttemptUtc = DateTime.MinValue;
        _lastExactVisibleText = Array.Empty<string>();
        _eventCaptureAvailable = false;
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        // A changed custom selector needs the observer reinstalled.
        if (UpdateLayouts())
            _reconnectRequested = true;
        if (!_reconnectRequested && _socket?.State == WebSocketState.Open && _contextId != 0) return;

        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            if (!_reconnectRequested && _socket?.State == WebSocketState.Open && _contextId != 0) return;
            await EnsureConnectedCoreAsync(cancellationToken);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private async Task EnsureConnectedCoreAsync(CancellationToken cancellationToken)
    {
        await ResetAsync();
        _reconnectRequested = false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(2));

        string targetJson = await _http.GetStringAsync(TargetsUri, linked.Token);
        using JsonDocument targets = JsonDocument.Parse(targetJson);

        string? debuggerUrl = null;
        int rootTargetCount = 0;
        foreach (JsonElement target in targets.RootElement.EnumerateArray())
        {
            if (!target.TryGetProperty("url", out JsonElement url) ||
                !string.Equals(url.GetString(), RootUiUrl, StringComparison.OrdinalIgnoreCase))
                continue;

            rootTargetCount++;
            if (string.IsNullOrWhiteSpace(debuggerUrl) &&
                target.TryGetProperty("webSocketDebuggerUrl", out JsonElement ws))
                debuggerUrl = ws.GetString();
        }

        if (string.IsNullOrWhiteSpace(debuggerUrl))
        {
            LogChangedTargetDiagnostic(targets.RootElement);
            throw new IOException("The game's root NUI target is not available yet.");
        }

        _lastTargetDiagnosticSignature = null;
        if (rootTargetCount > 1)
        {
            if (!_multipleRootTargetsLogged)
            {
                DiagnosticLogger.Warn(
                    $"The game exposed {rootTargetCount} root NUI targets; Afterline selected the first debugger-capable entry.");
                _multipleRootTargetsLogged = true;
            }
        }
        else
        {
            _multipleRootTargetsLogged = false;
        }

        Uri socketUri = new(debuggerUrl);
        if (!IsLoopback(socketUri))
            throw new IOException("Refusing a non-local game DevTools WebSocket endpoint.");

        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(socketUri, linked.Token);
        _socket = socket;
        var connectionCts = new CancellationTokenSource();
        _connectionCts = connectionCts;
        _receivePump = Task.Run(() => ReceivePumpAsync(socket, connectionCts.Token));

        // Enable runtime events first so every frame's page context is known.
        // That lets the loading screen's server address be read even while
        // the loading screen (a nui:// page) is the only frame on screen.
        bool runtimeEnabled = false;
        try
        {
            await RequestAsync("Runtime.enable", new { }, linked.Token);
            runtimeEnabled = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        JsonElement frameTree = await RequestAsync("Page.getFrameTree", new { }, linked.Token);
        IReadOnlyList<string> frameIds = CollectNuiFrameIds(frameTree);
        if (frameIds.Count == 0)
        {
            if (runtimeEnabled)
                await TryReadLoadingScreenAddressAsync(linked.Token);
            LogChangedFrameDiagnostic(frameTree);
            throw new IOException("The game's chat frame is not available yet.");
        }

        (string frameId, int contextId, ChatProbeResult? probe) =
            await PickChatFrameAsync(frameIds, linked.Token);
        if (probe is { Index: >= 0 })
            _lastFrameDiagnosticSignature = null;
        else
            LogChangedFrameDiagnostic(frameTree);

        _frameId = frameId;
        _contextId = contextId;
        NoteProbe(probe);

        try
        {
            if (!runtimeEnabled)
                await RequestAsync("Runtime.enable", new { }, linked.Token);
            await RequestAsync("Runtime.addBinding", new
            {
                name = ChatChangedBinding,
                executionContextId = _contextId
            }, linked.Token);

            Interlocked.Increment(ref _readerGeneration);
            JsonElement observer = await RequestAsync("Runtime.evaluate", new
            {
                expression = Scripts.Observer,
                contextId = _contextId,
                returnByValue = true
            }, linked.Token);
            _eventCaptureAvailable =
                observer.TryGetProperty("result", out JsonElement observerResult) &&
                observerResult.TryGetProperty("value", out JsonElement observerValue) &&
                observerValue.ValueKind == JsonValueKind.True;
            if (!_eventCaptureAvailable)
                throw new IOException("Game chat observer could not be installed.");

            _observerFallbackLogged = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _eventCaptureAvailable = false;
            if (!_observerFallbackLogged)
            {
                _observerFallbackLogged = true;
                DiagnosticLogger.Warn(
                    $"Immediate game chat events are unavailable; using rapid reconciliation capture. {ex.Message}");
            }
        }
    }

    private async Task RefreshServerInfoAsync(CancellationToken cancellationToken)
    {
        ServerHint hint = await ReadServerHintAsync(cancellationToken);
        string? address = NullIfBlank(hint.Address);
        string? name = CleanServerName(NullIfBlank(hint.Name));
        // Addresses from the root page come from the game client itself. The
        // loading screen is a server's own page, so its value is only trusted
        // for HTTP lookups when it is a public IP address.
        bool fromRootPage = address is not null;

        if (address is null)
        {
            address = await TryReadLoadingScreenAddressAsync(cancellationToken) ?? _handoverAddress;
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            if (!_missingServerHintLogged)
            {
                _missingServerHintLogged = true;
                DiagnosticLogger.Warn(
                    "Game chat NUI was reached, but no active server address was exposed by the root page or the loading screen.");
            }
            _currentServer = ServerSessionInfo.Unknown;
            _lastResolutionAddress = null;
            _chatWithoutAddress = await HasChatSurfaceAsync(cancellationToken);
            if (_chatWithoutAddress && !_unknownAddressCaptureLogged)
            {
                _unknownAddressCaptureLogged = true;
                DiagnosticLogger.Warn(
                    "The game no longer exposes the server address after the loading screen. Chat is visible, so it is being captured as Unknown Server until an address is seen.");
            }
            return;
        }

        _missingServerHintLogged = false;
        _chatWithoutAddress = false;
        bool allowNetworkLookup = fromRootPage || IsPublicIpEndpoint(address);

        string normalizedAddress = NormalizeAddress(address);
        if (ServerSessionInfo.IsGenericServerName(name)) name = null;

        if (string.IsNullOrWhiteSpace(name) && _resolvedNames.TryGetValue(normalizedAddress, out string? cachedName))
            name = cachedName;

        bool addressChanged = !string.Equals(
            normalizedAddress,
            _lastResolutionAddress,
            StringComparison.OrdinalIgnoreCase);

        bool shouldResolve = allowNetworkLookup &&
            string.IsNullOrWhiteSpace(name) &&
            (addressChanged || DateTime.UtcNow - _lastResolutionAttemptUtc >= TimeSpan.FromSeconds(5));

        if (shouldResolve)
        {
            _lastResolutionAddress = normalizedAddress;
            _lastResolutionAttemptUtc = DateTime.UtcNow;

            string? resolved = await TryResolveServerNameAsync(address, cancellationToken);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                name = resolved;
                _resolvedNames[normalizedAddress] = resolved;
            }
        }
        else if (addressChanged)
        {
            _lastResolutionAddress = normalizedAddress;
        }

        ServerTimeZoneHint timeZone = _resolvedTimeZones.TryGetValue(
            normalizedAddress,
            out ServerTimeZoneHint? cachedTimeZone)
            ? cachedTimeZone ?? ServerTimeZoneHint.Empty
            : ServerTimeZoneHint.Empty;
        bool shouldResolveTimeZone = allowNetworkLookup &&
            timeZone == ServerTimeZoneHint.Empty &&
            (!string.Equals(
                 normalizedAddress,
                 _lastTimeZoneResolutionAddress,
                 StringComparison.OrdinalIgnoreCase) ||
             DateTime.UtcNow - _lastTimeZoneResolutionAttemptUtc >= TimeSpan.FromMinutes(15));
        if (shouldResolveTimeZone)
        {
            _lastTimeZoneResolutionAddress = normalizedAddress;
            _lastTimeZoneResolutionAttemptUtc = DateTime.UtcNow;
            ServerTimeZoneHint resolved = await TryResolveServerTimeZoneAsync(
                address,
                cancellationToken);
            if (resolved != ServerTimeZoneHint.Empty)
            {
                timeZone = resolved;
                _resolvedTimeZones[normalizedAddress] = resolved;
            }
        }

        _currentServer = new ServerSessionInfo
        {
            Address = address,
            Name = name,
            TimeZoneIdHint = timeZone.TimeZoneId,
            UtcOffsetMinutesHint = timeZone.UtcOffsetMinutes
        };
    }

    // Reads nuiHandoverData.serverAddress from the loading screen frame's page
    // context while that frame exists, and remembers it. Rate-limited.
    private async Task<string?> TryReadLoadingScreenAddressAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastAddressSearchUtc < AddressSearchInterval) return null;
        _lastAddressSearchUtc = DateTime.UtcNow;

        try
        {
            JsonElement frameTree = await RequestAsync("Page.getFrameTree", new { }, cancellationToken);
            foreach (string frameId in CollectFrameIdsByName(frameTree, LoadingScreenFrameName))
            {
                if (!_defaultContexts.TryGetValue(frameId, out int contextId)) continue;

                JsonElement result = await RequestAsync("Runtime.evaluate", new
                {
                    expression = ReadHandoverAddressExpression,
                    contextId,
                    returnByValue = true
                }, cancellationToken);

                if (!result.TryGetProperty("result", out JsonElement runtimeResult) ||
                    !runtimeResult.TryGetProperty("value", out JsonElement value) ||
                    value.ValueKind != JsonValueKind.String)
                    continue;

                string? address = NullIfBlank(value.GetString());
                if (address is null || !IsPlausibleServerAddress(address)) continue;

                if (!string.Equals(address, _handoverAddress, StringComparison.OrdinalIgnoreCase))
                    DiagnosticLogger.Info("Server address read from the game's loading screen.");
                _handoverAddress = address;
                return address;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The loading screen can close at any moment; try again later.
        }

        return null;
    }

    // Whether the current chat frame shows a known chat layout. Checked at
    // most every few seconds; only used when no server address is known.
    private async Task<bool> HasChatSurfaceAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastChatWithoutAddressCheckUtc < AddressSearchInterval)
            return _chatWithoutAddress;
        _lastChatWithoutAddressCheckUtc = DateTime.UtcNow;

        ChatProbeResult? probe = await TryProbeAsync(_contextId, cancellationToken);
        return probe is { HasChat: true };
    }

    // Forget the remembered loading screen address, e.g. when the game closes.
    public void ForgetServerAddress()
    {
        _handoverAddress = null;
        _chatWithoutAddress = false;
        _unknownAddressCaptureLogged = false;
    }

    internal static IReadOnlyList<string> CollectFrameIdsByName(JsonElement result, string frameName)
    {
        var ids = new List<string>();
        if (result.TryGetProperty("frameTree", out JsonElement frameTree))
            CollectFrameIdsByNameRecursive(frameTree, frameName, ids);
        return ids;
    }

    private static void CollectFrameIdsByNameRecursive(JsonElement tree, string frameName, List<string> ids)
    {
        if (tree.TryGetProperty("frame", out JsonElement frame) &&
            frame.TryGetProperty("name", out JsonElement name) &&
            string.Equals(name.GetString(), frameName, StringComparison.Ordinal) &&
            frame.TryGetProperty("id", out JsonElement id) &&
            id.GetString() is string idText &&
            !string.IsNullOrWhiteSpace(idText))
            ids.Add(idText);

        if (!tree.TryGetProperty("childFrames", out JsonElement children) || children.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement child in children.EnumerateArray())
            CollectFrameIdsByNameRecursive(child, frameName, ids);
    }

    // host:port with a sane length and character set (IPv4, [IPv6] or a name).
    internal static bool IsPlausibleServerAddress(string address)
    {
        if (address.Length is < 3 or > 255) return false;
        foreach (char c in address)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']'))
                return false;
        }
        return TryBuildServerBaseUri(address, out Uri? uri) && !string.IsNullOrEmpty(uri.Host);
    }

    // True only for a public IP address literal with a port: never loopback,
    // private, link-local, carrier-grade NAT or unique-local ranges, and never
    // a host name. Used before making HTTP requests to an address that came
    // from a server's own loading screen page.
    internal static bool IsPublicIpEndpoint(string address)
    {
        if (!TryBuildServerBaseUri(address, out Uri? uri)) return false;
        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? ip)) return false;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return !(b[0] == 10 ||
                     b[0] == 0 ||
                     (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                     (b[0] == 192 && b[1] == 168) ||
                     (b[0] == 169 && b[1] == 254) ||
                     (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                     b[0] >= 224);
        }

        return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast ||
                 (ip.GetAddressBytes()[0] & 0xFE) == 0xFC);
    }

    private async Task<ServerTimeZoneHint> TryResolveServerTimeZoneAsync(
        string address,
        CancellationToken cancellationToken)
    {
        if (!TryBuildServerBaseUri(address, out Uri? baseUri))
            return ServerTimeZoneHint.Empty;

        JsonDocument? info = await TryReadJsonAsync(
            new Uri(baseUri, "/info.json"),
            cancellationToken);
        if (info is null) return ServerTimeZoneHint.Empty;

        using (info)
        {
            IEnumerable<JsonElement> sources = info.RootElement
                .TryGetProperty("vars", out JsonElement vars) && vars.ValueKind == JsonValueKind.Object
                ? new[] { vars, info.RootElement }
                : new[] { info.RootElement };

            foreach (JsonElement source in sources)
            {
                foreach (string property in ServerTimeZoneProperties)
                {
                    string? value = TryGetRawString(source, property);
                    if (ServerTimeService.TryParseServerHint(
                            value,
                            out string? timeZoneId,
                            out int? utcOffsetMinutes))
                        return new ServerTimeZoneHint(timeZoneId, utcOffsetMinutes);
                }
            }
        }

        return ServerTimeZoneHint.Empty;
    }

    private async Task<ServerHint> ReadServerHintAsync(CancellationToken cancellationToken)
    {
        JsonElement result = await RequestAsync("Runtime.evaluate", new
        {
            expression = ReadServerStateExpression,
            returnByValue = true
        }, cancellationToken);

        if (!result.TryGetProperty("result", out JsonElement runtimeResult) ||
            !runtimeResult.TryGetProperty("value", out JsonElement valueElement))
            return new ServerHint();

        string? json = valueElement.GetString();
        if (string.IsNullOrWhiteSpace(json)) return new ServerHint();

        try
        {
            return JsonSerializer.Deserialize<ServerHint>(json, ServerHintJsonOptions) ?? new ServerHint();
        }
        catch
        {
            return new ServerHint();
        }
    }

    private async Task<string?> TryResolveServerNameAsync(string address, CancellationToken cancellationToken)
    {
        if (!TryBuildServerBaseUri(address, out Uri? baseUri))
            return null;

        // Project name is usually available from info.json.
        JsonDocument? info = await TryReadJsonAsync(new Uri(baseUri, "/info.json"), cancellationToken);
        if (info is not null)
        {
            using (info)
            {
                if (info.RootElement.TryGetProperty("vars", out JsonElement vars) && vars.ValueKind == JsonValueKind.Object)
                {
                    foreach (string property in ServerVariableNameProperties)
                    {
                        string? parsed = TryGetCleanString(vars, property);
                        if (!string.IsNullOrWhiteSpace(parsed) && !ServerSessionInfo.IsGenericServerName(parsed))
                            return parsed;
                    }
                }

                foreach (string property in ServerRootNameProperties)
                {
                    string? parsed = TryGetCleanString(info.RootElement, property);
                    if (!string.IsNullOrWhiteSpace(parsed) && !ServerSessionInfo.IsGenericServerName(parsed))
                        return parsed;
                }
            }
        }

        // FiveM's dynamic endpoint explicitly exposes sv_hostname and is a useful
        // fallback when info.json does not include a friendly name.
        JsonDocument? dynamic = await TryReadJsonAsync(new Uri(baseUri, "/dynamic.json"), cancellationToken);
        if (dynamic is not null)
        {
            using (dynamic)
            {
                string? parsed = TryGetCleanString(dynamic.RootElement, "hostname");
                if (!string.IsNullOrWhiteSpace(parsed) && !ServerSessionInfo.IsGenericServerName(parsed))
                    return parsed;
            }
        }

        return null;
    }

    private async Task<JsonDocument?> TryReadJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromMilliseconds(1000));
            string json = await _http.GetStringAsync(uri, linked.Token);
            return JsonDocument.Parse(json);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryBuildServerBaseUri(
        string address,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? baseUri)
    {
        baseUri = null;
        string candidate = address.Trim();

        if (candidate.StartsWith("udp://", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            candidate = candidate[(candidate.IndexOf("://", StringComparison.Ordinal) + 3)..];

        if (!candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            candidate = "http://" + candidate;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            return false;

        baseUri = parsed;
        return true;
    }

    private static string? TryGetCleanString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.String) return null;
        return CleanServerName(NullIfBlank(value.GetString()));
    }

    private static string? TryGetRawString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out JsonElement value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => NullIfBlank(value.GetString()),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static string? CleanServerName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '^' && i + 1 < value.Length && char.IsDigit(value[i + 1]))
            {
                i++;
                continue;
            }
            builder.Append(value[i]);
        }

        string cleaned = string.Join(" ", builder.ToString()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        if (string.IsNullOrWhiteSpace(cleaned) || ServerSessionInfo.IsGenericServerName(cleaned))
            return null;

        return cleaned.Trim();
    }

    private static string NormalizeAddress(string address)
        => address.Trim().TrimEnd('/').ToLowerInvariant();

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsLoopback(Uri uri)
    {
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(uri.Host, out IPAddress? address) && IPAddress.IsLoopback(address);
    }

    private void LogChangedTargetDiagnostic(JsonElement targets)
    {
        var urls = new List<string>();
        if (targets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement target in targets.EnumerateArray())
            {
                if (urls.Count >= 8) break;
                if (target.TryGetProperty("url", out JsonElement url) &&
                    !string.IsNullOrWhiteSpace(url.GetString()))
                    urls.Add(TruncateDiagnosticValue(url.GetString()!));
            }
        }

        string signature = urls.Count == 0 ? "none" : string.Join(" | ", urls);
        if (string.Equals(signature, _lastTargetDiagnosticSignature, StringComparison.Ordinal)) return;
        _lastTargetDiagnosticSignature = signature;
        DiagnosticLogger.Warn($"Game DevTools target check found no root NUI target. Exposed target URLs: {signature}");
    }

    private void LogChangedFrameDiagnostic(JsonElement frameTree)
    {
        var urls = new List<string>();
        CollectFrameUrls(frameTree, urls);
        string signature = urls.Count == 0 ? "none" : string.Join(" | ", urls);
        if (string.Equals(signature, _lastFrameDiagnosticSignature, StringComparison.Ordinal)) return;
        _lastFrameDiagnosticSignature = signature;
        string layouts = string.Join(", ", Scripts.Layouts.Select(layout => $"{layout.Container} | {layout.Rows}"));
        DiagnosticLogger.Warn($"The game's root NUI was reached without a recognised chat layout. Exposed frame URLs: {signature}. Layouts tried: {layouts}");
    }

    private static void CollectFrameUrls(JsonElement value, ICollection<string> urls)
    {
        if (urls.Count >= 8 || value.ValueKind != JsonValueKind.Object) return;
        if (value.TryGetProperty("frameTree", out JsonElement nestedFrameTree))
            CollectFrameUrls(nestedFrameTree, urls);
        if (value.TryGetProperty("frame", out JsonElement frame) &&
            frame.TryGetProperty("url", out JsonElement url) &&
            !string.IsNullOrWhiteSpace(url.GetString()))
            urls.Add(TruncateDiagnosticValue(url.GetString()!));

        if (!value.TryGetProperty("childFrames", out JsonElement children) ||
            children.ValueKind != JsonValueKind.Array) return;
        foreach (JsonElement child in children.EnumerateArray())
        {
            CollectFrameUrls(child, urls);
            if (urls.Count >= 8) break;
        }
    }

    private static string TruncateDiagnosticValue(string value)
        => value.Length <= 180 ? value : value[..180] + "…";

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        ClientWebSocket? socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
            throw new IOException("Game DevTools is not connected.");

        int id = Interlocked.Increment(ref _requestId);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
        var completion = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingRequests.TryAdd(id, completion))
            throw new IOException("Game DevTools request identifier collision.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await _sendGate.WaitAsync(linked.Token);
            try
            {
                await socket.SendAsync(
                    payload.AsMemory(),
                    WebSocketMessageType.Text,
                    true,
                    linked.Token);
            }
            finally
            {
                _sendGate.Release();
            }

            JsonElement response = await completion.Task.WaitAsync(linked.Token);

            if (response.TryGetProperty("error", out _))
                throw new IOException($"Game DevTools rejected {method}.");

            return response.TryGetProperty("result", out JsonElement result)
                ? result.Clone()
                : EmptyResult;
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    // Keeps frameId -> default page context ids up to date, so a frame's own
    // page globals (such as the loading screen's nuiHandoverData) can be read.
    private bool TrackExecutionContext(JsonElement message)
    {
        if (!message.TryGetProperty("method", out JsonElement method)) return false;
        string? name = method.GetString();
        message.TryGetProperty("params", out JsonElement parameters);

        switch (name)
        {
            case "Runtime.executionContextCreated":
                if (parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("context", out JsonElement context) &&
                    context.TryGetProperty("id", out JsonElement id) &&
                    id.TryGetInt32(out int contextId) &&
                    context.TryGetProperty("auxData", out JsonElement aux) &&
                    aux.ValueKind == JsonValueKind.Object &&
                    aux.TryGetProperty("isDefault", out JsonElement isDefault) &&
                    isDefault.ValueKind == JsonValueKind.True &&
                    aux.TryGetProperty("frameId", out JsonElement frameId) &&
                    frameId.GetString() is string frameIdText)
                    _defaultContexts[frameIdText] = contextId;
                return true;
            case "Runtime.executionContextDestroyed":
                if (parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("executionContextId", out JsonElement destroyed) &&
                    destroyed.TryGetInt32(out int destroyedId))
                {
                    foreach ((string key, int value) in _defaultContexts)
                    {
                        if (value == destroyedId) _defaultContexts.TryRemove(key, out _);
                    }
                }
                return true;
            case "Runtime.executionContextsCleared":
                _defaultContexts.Clear();
                return true;
            default:
                return false;
        }
    }

    private async Task ReceivePumpAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   socket.State == WebSocketState.Open)
            {
                JsonElement message = await ReceiveAsync(socket, cancellationToken);
                if (message.TryGetProperty("id", out JsonElement responseId) &&
                    responseId.TryGetInt32(out int id) &&
                    _pendingRequests.TryRemove(id, out TaskCompletionSource<JsonElement>? completion))
                {
                    completion.TrySetResult(message);
                    continue;
                }

                HandleProtocolEvent(message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            Exception reason = failure ?? new IOException("Game DevTools connection closed.");
            foreach ((int id, TaskCompletionSource<JsonElement> completion) in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(id, out _))
                    completion.TrySetException(reason);
            }

            if (failure is not null)
            {
                try { socket.Abort(); }
                catch { }
            }
        }
    }

    private void HandleProtocolEvent(JsonElement message)
    {
        if (TrackExecutionContext(message)) return;

        if (!message.TryGetProperty("method", out JsonElement method) ||
            !string.Equals(method.GetString(), "Runtime.bindingCalled", StringComparison.Ordinal) ||
            !message.TryGetProperty("params", out JsonElement parameters) ||
            !parameters.TryGetProperty("name", out JsonElement name) ||
            !string.Equals(name.GetString(), ChatChangedBinding, StringComparison.Ordinal) ||
            !parameters.TryGetProperty("payload", out JsonElement payloadElement))
        {
            return;
        }

        try
        {
            if (!TryDecodeObserverPayload(
                    payloadElement.GetString() ?? string.Empty,
                    out ObservedChatSnapshot? snapshot) ||
                snapshot is null)
                return;

            _observedSnapshots.Writer.TryWrite(snapshot with
            {
                ReaderGeneration = Interlocked.Read(ref _readerGeneration)
            });
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("Game chat-change event could not be decoded.", ex);
        }
    }

    private static bool TryDecodeObserverPayload(
        string payload,
        out ObservedChatSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            ObserverEnvelope? envelope = JsonSerializer.Deserialize<ObserverEnvelope>(payload);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.LinesJson))
                return false;

            CapturedChatLine[] lines = JsonSerializer.Deserialize<CapturedChatLine[]>(
                envelope.LinesJson) ?? Array.Empty<CapturedChatLine>();
            DateTimeOffset observedAt = envelope.ObservedAtUnixMilliseconds > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(envelope.ObservedAtUnixMilliseconds)
                : DateTimeOffset.UtcNow;
            CapturedChatLine[] added = string.IsNullOrWhiteSpace(envelope.AddedLinesJson)
                ? Array.Empty<CapturedChatLine>()
                : JsonSerializer.Deserialize<CapturedChatLine[]>(envelope.AddedLinesJson)
                    ?? Array.Empty<CapturedChatLine>();
            snapshot = new ObservedChatSnapshot(
                lines,
                observedAt,
                added,
                envelope.IsBaseline,
                0,
                envelope.IsChatSurfaceUnavailable);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void RunEventCaptureSmokeTest()
    {
        var line = new CapturedChatLine(
            "[15:27:41] (( test ))",
            new[] { new ChatColorRun(0, 23, 220, 30, 40) });
        const long observedMilliseconds = 1_788_797_261_250;
        string payload = JsonSerializer.Serialize(new ObserverEnvelope
        {
            ObservedAtUnixMilliseconds = observedMilliseconds,
            LinesJson = JsonSerializer.Serialize(new[] { line }),
            AddedLinesJson = JsonSerializer.Serialize(new[] { line })
        });

        if (!TryDecodeObserverPayload(payload, out ObservedChatSnapshot? snapshot) ||
            snapshot is null ||
            snapshot.ObservedAtUtc != DateTimeOffset.FromUnixTimeMilliseconds(observedMilliseconds) ||
            snapshot.Lines.Count != 1 ||
            snapshot.AddedLines?.Count != 1 ||
            snapshot.Lines[0].Text != line.Text ||
            snapshot.AddedLines[0].Text != line.Text ||
            snapshot.Lines[0].ColorRuns.Count != 1)
        {
            throw new InvalidOperationException("Immediate game chat event decoding failed.");
        }

        string baselinePayload = JsonSerializer.Serialize(new ObserverEnvelope
        {
            ObservedAtUnixMilliseconds = observedMilliseconds,
            LinesJson = JsonSerializer.Serialize(new[] { line }),
            IsBaseline = true
        });
        if (!TryDecodeObserverPayload(baselinePayload, out ObservedChatSnapshot? baseline) ||
            baseline is null ||
            !baseline.IsBaseline ||
            baseline.AddedLines is not { Count: 0 })
        {
            throw new InvalidOperationException(
                "Game chat baseline was not kept separate from appended events.");
        }

        string unavailablePayload = JsonSerializer.Serialize(new ObserverEnvelope
        {
            ObservedAtUnixMilliseconds = observedMilliseconds,
            LinesJson = "[]",
            IsChatSurfaceUnavailable = true
        });
        if (!TryDecodeObserverPayload(unavailablePayload, out ObservedChatSnapshot? unavailable) ||
            unavailable is null ||
            !unavailable.IsChatSurfaceUnavailable)
        {
            throw new InvalidOperationException(
                "Game chat surface loss was not surfaced to the capture coordinator.");
        }

        string observerExpression = BuildObserverExpression(KnownLayouts);
        string[] requiredObserverFeatures =
        {
            "new MutationObserver",
            "requestAnimationFrame",
            "ObservedAtUnixMilliseconds:Date.now()",
            "getComputedStyle(node,'::before')",
            "state.knownRows=new WeakSet()",
            "function readAddedRow(row)",
            "window.__afterlineReadChatRow=readRow",
            "state.isBaseline&&state.pendingRows.length===0",
            "var lines=baseline?",
            "AddedLinesJson:JSON.stringify(added)",
            "IsBaseline:baseline",
            "IsChatSurfaceUnavailable:true",
            ChatChangedBinding,
            "function schedule(){if(!state.frame)state.frame=requestAnimationFrame(emit);}",
            "function afterlineFindChat(layouts)",
            "afterlineIsDirectRows(state.layout)"
        };
        if (requiredObserverFeatures.Any(feature =>
                !observerExpression.Contains(feature, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Immediate game chat observer is incomplete.");
        }

        if (observerExpression.Contains(HelpersPlaceholder, StringComparison.Ordinal) ||
            observerExpression.Contains(LayoutsPlaceholder, StringComparison.Ordinal) ||
            observerExpression.Contains("quietDelay", StringComparison.Ordinal) ||
            observerExpression.Contains("window.addEventListener('message'", StringComparison.Ordinal) ||
            observerExpression.Contains("rows.indexOf(row)", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Immediate game chat observer still batches or reacts to unrelated window messages.");
        }
    }

    private async Task<JsonElement> ReceiveAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        ValueWebSocketReceiveResult first = await socket.ReceiveAsync(
            _receiveBuffer.AsMemory(),
            cancellationToken);
        if (first.MessageType == WebSocketMessageType.Close)
            throw new IOException("Game DevTools connection closed.");

        if (first.EndOfMessage)
        {
            using JsonDocument document = JsonDocument.Parse(
                _receiveBuffer.AsMemory(0, first.Count));
            return document.RootElement.Clone();
        }

        using var stream = new MemoryStream(Math.Max(16 * 1024, first.Count * 2));
        stream.Write(_receiveBuffer, 0, first.Count);

        while (true)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(
                _receiveBuffer.AsMemory(),
                cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException("Game DevTools connection closed.");

            stream.Write(_receiveBuffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }

        using JsonDocument doc = JsonDocument.Parse(
            stream.GetBuffer().AsMemory(0, checked((int)stream.Length)));
        return doc.RootElement.Clone();
    }

    private sealed class ObserverEnvelope
    {
        public long ObservedAtUnixMilliseconds { get; set; }
        public string LinesJson { get; set; } = string.Empty;
        public string AddedLinesJson { get; set; } = string.Empty;
        public bool IsBaseline { get; set; }
        public bool IsChatSurfaceUnavailable { get; set; }
    }

    private static JsonElement CreateEmptyResult()
    {
        using JsonDocument document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    // NUI resource frames in preference order: the "client" frame Afterline has
    // always read, then the default Cfx chat resource, then every other
    // cfx-nui-<resource> frame (custom chat UIs).
    internal static IReadOnlyList<string> CollectNuiFrameIds(JsonElement result)
    {
        var frames = new List<(string Id, string Url)>();
        if (result.TryGetProperty("frameTree", out JsonElement frameTree))
            CollectNuiFramesRecursive(frameTree, frames);

        return frames
            .OrderBy(frame => FramePriority(frame.Url))
            .Select(frame => frame.Id)
            .ToArray();
    }

    private static int FramePriority(string url)
    {
        if (url.StartsWith(ClientFramePrefix, StringComparison.OrdinalIgnoreCase)) return 0;
        if (url.StartsWith(ChatFramePrefix, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static void CollectNuiFramesRecursive(JsonElement tree, List<(string Id, string Url)> frames)
    {
        if (tree.TryGetProperty("frame", out JsonElement frame) &&
            frame.TryGetProperty("url", out JsonElement url) &&
            url.GetString() is string urlText &&
            urlText.StartsWith(NuiFramePrefix, StringComparison.OrdinalIgnoreCase) &&
            frame.TryGetProperty("id", out JsonElement id) &&
            id.GetString() is string idText &&
            !string.IsNullOrWhiteSpace(idText))
            frames.Add((idText, urlText));

        if (!tree.TryGetProperty("childFrames", out JsonElement children) || children.ValueKind != JsonValueKind.Array)
            return;

        foreach (JsonElement child in children.EnumerateArray())
            CollectNuiFramesRecursive(child, frames);
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        _connectionGate.Dispose();
        _sendGate.Dispose();
        _http.Dispose();
    }

    private sealed class ChatProbeResult
    {
        public int Index { get; set; } = -1;
        public int RowCount { get; set; }
        public string[]? Invalid { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<ChatLayout>? Layouts { get; set; }

        public bool HasChat => Index >= 0;
        public bool HasLines => Index >= 0 && RowCount > 0;
    }

    private sealed class ServerHint
    {
        public string? Address { get; set; }
        public string? Name { get; set; }
    }

    private sealed record ServerTimeZoneHint(
        string? TimeZoneId,
        int? UtcOffsetMinutes)
    {
        public static ServerTimeZoneHint Empty { get; } = new(null, null);
    }
}
