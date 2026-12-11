using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>The Design tab's canvas (design-tools.md §4.1, board A) as the app shows it in one web view: Mason's canvas
/// page at canvas.design.mason.invalid, and each frame in a sandboxed iframe on a fresh origin of its own
/// (fN.design.mason.invalid) that can load only files under design/ and nothing from the network. A small script Mason
/// adds to each frame picks elements for Comment and Edit text, applies knobs live and patches the frame in place.</summary>
public static class CodeDesignCanvas
{
    public const string Domain = "design.mason.invalid", CanvasHost = "canvas." + Domain;
    public static string CanvasUrl => "https://" + CanvasHost + "/";
    public static string FrameOrigin(int index) => "https://f" + index + "." + Domain;

    /// <summary>The frame host's index ("f3.design.mason.invalid" → 3), or -1 when it is not a frame host.</summary>
    public static int FrameIndex(string host) =>
        Regex.Match(host, @"^f(\d{1,4})\." + Regex.Escape(Domain) + "$", RegexOptions.IgnoreCase) is { Success: true } m ? int.Parse(m.Groups[1].Value) : -1;

    public sealed record Response(int Status, byte[] Body, string Type, string Policy);

    /// <summary>What the web view gets for a request: the canvas page, a file under design/ for a frame host (frames
    /// get Mason's script), and 403 for anything else.</summary>
    public static Response Serve(string workspace, Uri uri, string canvasHtml)
    {
        if (uri.Host.Equals(CanvasHost, StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath == "/" ? new(200, Encoding.UTF8.GetBytes(canvasHtml), "text/html; charset=utf-8", CanvasPolicy) : new(404, [], "text/plain", CanvasPolicy);
        int index = FrameIndex(uri.Host);
        if (index < 0 || uri.Scheme != "https") return new(403, [], "text/plain", "default-src 'none'");
        var origin = FrameOrigin(index);
        var policy = FramePolicy(origin);
        var relative = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        var folder = CodeDesign.FolderOf(workspace) ?? CodeDesign.Folder;
        if (!CodeDesign.Normalize(relative).StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)) return new(403, [], "text/plain", policy);
        string full;
        try { full = new CodeWorkspace(workspace).Resolve(relative); }
        catch (Exception e) when (e is CodeWorkspacePathException or UnauthorizedAccessException or ArgumentException or IOException) { return new(403, [], "text/plain", policy); }
        // A frame still being written has no file yet: an empty page that its streamed text is patched into.
        if (!File.Exists(full)) return CodeDesign.IsFrame(relative, folder) && !relative.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            ? new(200, Encoding.UTF8.GetBytes(Inject("<!doctype html><html><head></head><body></body></html>")), "text/html; charset=utf-8", policy)
            : new(404, [], "text/plain", policy);
        var bytes = File.ReadAllBytes(full);
        var type = CodeDesignRender.Mime(full);
        if (type == "text/html") return new(200, Encoding.UTF8.GetBytes(Inject(Encoding.UTF8.GetString(bytes))), "text/html; charset=utf-8", policy);
        if (type == "image/svg+xml" && CodeDesign.IsFrame(relative, folder)) return new(200, Encoding.UTF8.GetBytes(SvgPage(Encoding.UTF8.GetString(bytes))), "text/html; charset=utf-8", policy);
        return new(200, bytes, type, policy);
    }

    public const string CanvasPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; frame-src https://*." + Domain + "; connect-src 'none'; form-action 'none'; base-uri 'none'";
    /// <summary>A frame loads only its own origin's files (design/): no network, no other frame's origin.</summary>
    public static string FramePolicy(string origin) =>
        $"default-src {origin}; script-src {origin} 'unsafe-inline' 'unsafe-eval'; style-src {origin} 'unsafe-inline'; img-src {origin} data: blob:; font-src {origin} data:; media-src {origin} data: blob:; connect-src 'none'; frame-src 'none'; worker-src 'none'; form-action 'none'; base-uri {origin}";

    /// <summary>A frame's HTML with Mason's frame script added first in the document.</summary>
    public static string Inject(string html)
    {
        var script = "<script>" + FrameScript + "</script>";
        var head = Regex.Match(html, @"<head\b[^>]*>", RegexOptions.IgnoreCase);
        if (head.Success) return html.Insert(head.Index + head.Length, script);
        var doctype = Regex.Match(html, @"<!doctype[^>]*>|<html\b[^>]*>", RegexOptions.IgnoreCase);
        return doctype.Success ? html.Insert(doctype.Index + doctype.Length, script) : script + html;
    }

    /// <summary>An SVG frame shown as a page (still picture, no scripts of its own), so it can be picked and commented.</summary>
    public static string SvgPage(string svg) =>
        "<!doctype html><html><head><script>" + FrameScript + "</script><style>html{color-scheme:light}html,body{margin:0;height:100%;background:#fff}svg{display:block;width:100%;height:100%}</style></head><body>" +
        CodeDesign.SafeSvg(svg) + "</body></html>";

    /// <summary>Mason's script in every frame: picks for Comment and Edit text, knobs, in-place patches and kept scroll.</summary>
    public const string FrameScript = """
        (()=>{if(window.__mason)return;window.__mason=1;let mode='',accent='#4f6bed',box=null,editing=null;const set={};
        const P=m=>{try{parent.postMessage(Object.assign({mason:1},m),'*')}catch(e){}};
        const clip=(s,n)=>{s=String(s||'').trim().replace(/\s+/g,' ');return s.length>n?s.slice(0,n-1)+'…':s};
        const sel=e=>{const parts=[];for(let n=e;n&&n.nodeType===1&&n!==document.documentElement&&parts.length<4;n=n.parentElement){if(n.id){parts.unshift('#'+CSS.escape(n.id));break}let s=n.tagName.toLowerCase();const c=String(n.getAttribute('class')||'').trim().split(/\s+/).filter(Boolean)[0];if(c)s+='.'+CSS.escape(c);const p=n.parentElement;if(p){const same=[...p.children].filter(x=>x.tagName===n.tagName);if(same.length>1)s+=':nth-of-type('+(same.indexOf(n)+1)+')'}parts.unshift(s);if(n===document.body)break}return parts.join(' > ')};
        const word=e=>{const t=e.tagName.toLowerCase();if(/^h[1-6]$/.test(t))return'the heading';if(t==='button'||e.getAttribute('role')==='button')return'the button';if(t==='a')return'the link';if(t==='img')return'the image';if(t==='input'||t==='textarea'||t==='select')return'the field';if(t==='p'||t==='span'||t==='li'||t==='label')return'the text';if(t==='nav')return'the navigation';if(t==='header')return'the header';if(t==='footer')return'the footer';if(t==='section'||t==='main'||t==='article')return'the section';if(t==='svg'||t==='path'||t==='rect'||t==='circle'||t==='g')return'the drawing';return'the '+t};
        const desc=e=>{const w=word(e),t=clip(e.innerText||e.getAttribute('alt')||e.getAttribute('aria-label')||e.value||'',40);return t?w+' “'+t+'”':w};
        const at=e=>{const r=e.getBoundingClientRect();return{x:Math.round(r.left+r.width/2+scrollX),y:Math.round(r.top+scrollY),cx:r.left+r.width/2,cy:r.bottom}};
        const outline=()=>{if(!box){box=document.createElement('div');box.style.cssText='position:fixed;pointer-events:none;z-index:2147483647;border:2px solid '+accent+';border-radius:3px;display:none'}if(!box.isConnected)document.documentElement.appendChild(box);return box};
        const show=e=>{const b=outline();if(!e||!mode){b.style.display='none';return}const r=e.getBoundingClientRect();Object.assign(b.style,{display:'block',left:(r.left-2)+'px',top:(r.top-2)+'px',width:(r.width+4)+'px',height:(r.height+4)+'px'})};
        const leaf=e=>{let n=e;while(n&&n.children&&n.children.length===1&&!(n.childNodes.length>1)&&n.children[0].innerText===n.innerText)n=n.children[0];return n};
        function edit(t){t=leaf(t);if(!String(t.innerText||'').trim())return;const old=t.innerText;editing=t;t.contentEditable='true';t.focus();const r=document.createRange();r.selectNodeContents(t);const s=getSelection();s.removeAllRanges();s.addRange(r);
          const done=()=>{t.removeEventListener('blur',done);t.contentEditable='false';editing=null;const now=t.innerText;if(now.trim()!==old.trim())P({edit:1,old:old.trim(),now:now.trim(),selector:sel(t),description:desc(t),...at(t)})};
          t.addEventListener('blur',done);t.addEventListener('keydown',k=>{if(k.key==='Enter'&&!k.shiftKey){k.preventDefault();t.blur()}if(k.key==='Escape'){t.innerText=old;t.blur()}})}
        addEventListener('mouseover',e=>{if(mode&&!editing)show(e.target)},true);
        addEventListener('click',e=>{if(!mode||editing&&editing.contains(e.target))return;e.preventDefault();e.stopPropagation();show(null);const t=e.target;if(mode==='comment')P({pick:1,selector:sel(t),text:clip(t.innerText||t.getAttribute('alt')||'',80),description:desc(t),...at(t)});else if(mode==='edit')edit(t)},true);
        addEventListener('message',ev=>{const d=ev.data||{};if(!d.mason)return;
          if('mode' in d){mode=d.mode||'';if(d.accent)accent=d.accent;if(box)box.style.borderColor=accent;show(null);document.documentElement.style.cursor=mode==='comment'?'crosshair':mode==='edit'?'text':''}
          if(d.knob){document.documentElement.style.setProperty(d.knob,d.value);set[d.knob]=1}
          if(d.reset){for(const k of Object.keys(set))document.documentElement.style.removeProperty(k)}
          if(typeof d.patch==='string'){const y=scrollY,doc=new DOMParser().parseFromString(d.patch,'text/html');document.head.innerHTML=doc.head.innerHTML;document.body.innerHTML=doc.body.innerHTML;for(const k of Object.keys(set))void 0;scrollTo(0,y)}
          if(typeof d.scrollTo==='number')scrollTo(0,d.scrollTo)});
        let st=0;addEventListener('scroll',()=>{clearTimeout(st);st=setTimeout(()=>P({scroll:Math.round(scrollY)}),120)},{passive:true});
        const h=/[#&]y=(\d+)/.exec(location.hash);if(h)addEventListener('load',()=>scrollTo(0,+h[1]));
        })();
        """;

    /// <summary>Mason's canvas page. The host posts {frames, focus, filter, zoom, mode, pins, drawing, patch, reload,
    /// knob, reset, theme} and hears {ready, zoom, focus, pick, edit, keep, scroll}.</summary>
    public static string Page() => CanvasHtml;

    const string CanvasHtml = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        :root{--ink:#222;--muted:#666;--accent:#4f6bed;--on-accent:#fff;--line:#ddd;--card:#fff;--bg:transparent;--font:'Segoe UI Variable Text','Segoe UI',sans-serif}
        html,body{margin:0;height:100%;overflow:hidden;background:var(--bg);font-family:var(--font);color:var(--ink);user-select:none}
        #stage{position:absolute;inset:0;overflow:hidden;cursor:default}#stage.panning{cursor:grabbing}
        #world{position:absolute;left:0;top:0;transform-origin:0 0}
        .frame{position:absolute}
        .sheet{position:absolute;left:0;top:0;background:#fff;box-shadow:0 1px 2px rgba(0,0,0,.18),0 6px 24px rgba(0,0,0,.10);border-radius:2px;overflow:hidden}
        .sheet iframe{border:0;display:block;background:#fff}
        .catch{position:absolute;inset:0;cursor:pointer}
        .focused .catch,.picking .catch{display:none}
        .frame.drawing .sheet{outline:2px solid var(--accent);outline-offset:2px}
        .frame.picked .sheet{outline:2px solid var(--accent);outline-offset:0}
        .label{position:absolute;left:0;white-space:nowrap;color:var(--muted);transform-origin:0 0;display:flex;gap:8px;align-items:center}
        .label .drawing{color:var(--accent)}
        .label button{font:inherit;border:1px solid var(--line);background:var(--card);color:var(--ink);border-radius:6px;padding:2px 10px;cursor:pointer}
        .label button.primary{background:var(--accent);border-color:var(--accent);color:var(--on-accent)}
        .pin{position:absolute;width:22px;height:22px;margin:-11px 0 0 -11px;border-radius:11px;background:var(--accent);color:var(--on-accent);font-size:12px;font-weight:600;display:flex;align-items:center;justify-content:center;box-shadow:0 1px 4px rgba(0,0,0,.3);transform-origin:50% 50%;pointer-events:none}
        .hidden{display:none!important}
        </style></head><body><div id="stage"><div id="world"></div></div><script>
        (()=>{const stage=document.getElementById('stage'),world=document.getElementById('world');
        let frames=[],focus=null,filter='all',mode='',z=1,px=40,py=40,pins=[],drawing={},versions={},scrolls={},variantsOf=null,boxes={},views={},fitted=false,keepLabel='Keep this one';
        const post=m=>{try{window.chrome.webview.postMessage(m)}catch(e){}};
        const phone=f=>f.w<600&&f.kind!=='svg',desktop=f=>f.w>=600&&f.kind!=='svg';
        const visible=()=>frames.filter(f=>variantsOf?(f.path===variantsOf||f.variantOf===variantsOf):focus?f.path===focus:f.variantOf?false:filter==='phone'?phone(f):filter==='desktop'?desktop(f):true);
        function layout(){boxes={};const list=visible(),gap=120,label=64;let x=0,y=0,row=0;const limit=Math.max(3200,...list.map(f=>f.w));
          const groups=[];for(const f of list){const g=f.deck&&!focus&&!variantsOf?groups.find(g=>g.deck===f.deck):null;if(g)g.items.push(f);else groups.push({deck:(!focus&&!variantsOf)?f.deck:null,items:[f]})}
          const singles=groups.filter(g=>!g.deck),decks=groups.filter(g=>g.deck);
          for(const g of singles){const f=g.items[0];if(x>0&&x+f.w>limit){x=0;y+=row+gap+label;row=0}boxes[f.path]={x,y};x+=f.w+gap;row=Math.max(row,f.h)}
          for(const g of decks){if(x>0){x=0;y+=row+gap+label;row=0}for(const f of g.items){boxes[f.path]={x,y};x+=f.w+gap/2;row=Math.max(row,f.h)}}}
        function apply(){world.style.transform='translate('+px+'px,'+py+'px) scale('+z+')';for(const el of world.querySelectorAll('.label')){el.style.transform='scale('+(1/z)+')';el.style.fontSize='12px'}for(const el of world.querySelectorAll('.pin'))el.style.transform='scale('+(1/z)+')';post({zoom:Math.round(z*100)})}
        function bounds(){const list=visible();if(!list.length)return null;let a=1e9,b=1e9,c=-1e9,d=-1e9;for(const f of list){const p=boxes[f.path];if(!p)continue;a=Math.min(a,p.x);b=Math.min(b,p.y);c=Math.max(c,p.x+f.w);d=Math.max(d,p.y+f.h+40)}return{x:a,y:b,w:c-a,h:d-b}}
        function fit(){const r=bounds();if(!r)return;const W=stage.clientWidth||800,H=stage.clientHeight||600,pad=48;z=Math.min(1,Math.max(.02,Math.min((W-pad*2)/r.w,(H-pad*2)/r.h)));px=(W-r.w*z)/2-r.x*z;py=Math.max(pad/2,(H-r.h*z)/2)-r.y*z;apply()}
        function actual(){const r=bounds();if(!r)return;const W=stage.clientWidth;z=1;px=Math.max(24,(W-r.w)/2)-r.x;py=24-r.y;apply()}
        function src(f,i){const v=versions[f.path]||0,y=scrolls[f.path]||0;return f.origin+'/'+f.path.split('/').map(encodeURIComponent).join('/')+'?v='+v+(y?'#y='+y:'')}
        function render(){layout();const keep=new Set();frames.forEach((f,i)=>{const p=boxes[f.path];let v=views[f.path];if(!p){if(v)v.el.classList.add('hidden');return}keep.add(f.path);
          if(!v){const el=document.createElement('div');el.className='frame';const sheet=document.createElement('div');sheet.className='sheet';const fr=document.createElement('iframe');fr.setAttribute('sandbox','allow-scripts allow-same-origin allow-forms');fr.setAttribute('title',f.name);fr.loading='lazy';sheet.appendChild(fr);const c=document.createElement('div');c.className='catch';c.title=f.name;c.addEventListener('click',()=>post({focus:f.path}));sheet.appendChild(c);el.appendChild(sheet);const lab=document.createElement('div');lab.className='label';el.appendChild(lab);world.appendChild(el);v=views[f.path]={el,sheet,fr,lab,url:''};fr.addEventListener('load',()=>{sendMode(v);sendKnobs(f.path)})}
          v.el.classList.remove('hidden');v.f=f;v.el.style.left=p.x+'px';v.el.style.top=p.y+'px';v.sheet.style.width=f.w+'px';v.sheet.style.height=f.h+'px';v.fr.style.width=f.w+'px';v.fr.style.height=f.h+'px';v.lab.style.top=(f.h+12)+'px';
          const url=src(f,i);if(v.url!==url&&!(v.url&&v.patching)){v.url=url;v.fr.src=url}
          v.el.classList.toggle('drawing',!!drawing[f.path]);v.el.classList.toggle('focused',focus===f.path);v.el.classList.toggle('picking',!!mode&&focus===f.path);
          v.lab.textContent='';const name=document.createElement('span');if(drawing[f.path]){name.className='drawing';name.textContent=f.name+' · drawing'}else name.textContent=f.name+' · '+f.w+'×'+f.h;v.lab.appendChild(name);
          if(variantsOf&&f.variantOf===variantsOf&&!drawing[f.path]){const b=document.createElement('button');b.className='primary';b.textContent=keepLabel;b.addEventListener('click',e=>{e.stopPropagation();post({keep:f.path})});v.lab.appendChild(b)}
          for(const old of v.sheet.querySelectorAll('.pin'))old.remove();pins.filter(n=>n.frame===f.path).forEach(n=>{const d=document.createElement('div');d.className='pin';d.textContent=n.n;d.style.left=n.x+'px';d.style.top=n.y+'px';v.sheet.appendChild(d)})});
          for(const k of Object.keys(views))if(!frames.some(f=>f.path===k)){views[k].el.remove();delete views[k]}apply()}
        function sendMode(v){try{v.fr.contentWindow.postMessage({mason:1,mode:focus===v.f.path?mode:'',accent:getComputedStyle(document.documentElement).getPropertyValue('--accent').trim()},'*')}catch(e){}}
        let knobs={};function sendKnobs(path){const k=knobs[path]||{};const v=views[path];if(!v)return;for(const [n,val] of Object.entries(k))try{v.fr.contentWindow.postMessage({mason:1,knob:n,value:val},'*')}catch(e){}}
        function toAll(m){for(const v of Object.values(views))try{v.fr.contentWindow.postMessage(Object.assign({mason:1},m),'*')}catch(e){}}
        window.addEventListener('message',ev=>{const d=ev.data||{};if(!d.mason)return;const v=Object.values(views).find(x=>x.fr.contentWindow===ev.source);if(!v)return;
          if(typeof d.scroll==='number'){scrolls[v.f.path]=d.scroll;return}
          const fb=v.fr.getBoundingClientRect(),cx=Math.round(fb.left+d.cx*z),cy=Math.round(fb.top+d.cy*z);
          if(d.pick)post({pick:v.f.path,selector:d.selector,text:d.text,description:d.description,x:d.x,y:d.y,cx,cy});
          if(d.edit)post({edit:v.f.path,old:d.old,now:d.now,selector:d.selector,description:d.description,x:d.x,y:d.y,cx,cy})});
        window.chrome&&window.chrome.webview&&window.chrome.webview.addEventListener('message',ev=>{const m=ev.data||{};
          if(m.theme){for(const [k,v] of Object.entries(m.theme))document.documentElement.style.setProperty(k,v);if(m.keep)keepLabel=m.keep}
          if(m.frames){const before=frames.length;frames=m.frames;if('focus' in m)focus=m.focus;if('variantsOf' in m)variantsOf=m.variantsOf;render();if(!fitted||m.fit||before===0){fitted=frames.length>0;fit()}}
          if('filter' in m&&!m.frames){filter=m.filter;render();fit()}
          if('focusOnly' in m){focus=m.focusOnly;variantsOf=m.variantsOf||null;render();fit()}
          if(m.drawing){drawing=m.drawing;render()}
          if(m.reload){for(const p of m.reload){versions[p]=(versions[p]||0)+1;const v=views[p];if(v)v.patching=false}render()}
          if(m.patch){const v=views[m.patch];if(v){v.patching=true;try{v.fr.contentWindow.postMessage({mason:1,patch:m.html},'*')}catch(e){}}}
          if('mode' in m){mode=m.mode;for(const v of Object.values(views))sendMode(v);render()}
          if(m.pins){pins=m.pins;render()}
          if(m.knob){(knobs[m.path]=knobs[m.path]||{})[m.knob]=m.value;if(m.all)for(const v of Object.values(views)){(knobs[v.f.path]=knobs[v.f.path]||{})[m.knob]=m.value}if(m.all)toAll({knob:m.knob,value:m.value});else sendKnobs(m.path)}
          if(m.reset){if(m.path){delete knobs[m.path];const v=views[m.path];if(v)try{v.fr.contentWindow.postMessage({mason:1,reset:1},'*')}catch(e){}}else{knobs={};toAll({reset:1})}}
          if(m.zoom==='fit')fit();else if(m.zoom==='100')actual();else if(m.zoom==='in'||m.zoom==='out'){const W=stage.clientWidth/2,H=stage.clientHeight/2,k=m.zoom==='in'?1.25:.8;px=W-(W-px)*k;py=H-(H-py)*k;z*=k;apply()}});
        stage.addEventListener('wheel',e=>{e.preventDefault();if(e.ctrlKey){const r=stage.getBoundingClientRect(),cx=e.clientX-r.left,cy=e.clientY-r.top,k=Math.exp(-e.deltaY*.0015),nz=Math.min(4,Math.max(.02,z*k));px=cx-(cx-px)*nz/z;py=cy-(cy-py)*nz/z;z=nz}else{px-=e.shiftKey?e.deltaY:e.deltaX;py-=e.shiftKey?0:e.deltaY}apply()},{passive:false});
        let drag=null;stage.addEventListener('pointerdown',e=>{if(e.target!==stage&&e.target!==world&&e.button!==1)return;drag={x:e.clientX,y:e.clientY,px,py};stage.classList.add('panning');stage.setPointerCapture(e.pointerId)});
        stage.addEventListener('pointermove',e=>{if(!drag)return;px=drag.px+e.clientX-drag.x;py=drag.py+e.clientY-drag.y;apply()});
        stage.addEventListener('pointerup',()=>{drag=null;stage.classList.remove('panning')});
        addEventListener('keydown',e=>{if(e.key==='f'||e.key==='F'){fit();e.preventDefault()}if(e.key==='Escape'&&focus)post({focus:null});if(e.ctrlKey&&(e.key==='0'))actual();if(e.ctrlKey&&(e.key==='='||e.key==='+')){z*=1.25;apply()}if(e.ctrlKey&&e.key==='-'){z*=.8;apply()}});
        addEventListener('resize',()=>{if(fitted)fit()});
        post({ready:1})})();
        </script></body></html>
        """;
}
