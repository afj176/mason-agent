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
        // design-live.md §5: a saved version is served at the frame's own path (?version=FILE), so its links still load.
        if (Regex.Match(uri.Query, @"[?&]version=([^&#]+)") is { Success: true } version && CodeDesign.IsFrame(relative, folder))
        {
            try
            {
                var text = DesignVersions.Read(workspace, CodeDesign.Normalize(relative), Uri.UnescapeDataString(version.Groups[1].Value));
                return new(200, Encoding.UTF8.GetBytes(relative.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? SvgPage(text) : Inject(text)), "text/html; charset=utf-8", policy);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return new(404, [], "text/plain", policy); }
        }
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
        // design-live.md §3, §7, §8: a short selector (".hero h1", "a.cta"), the selected element's properties and the
        // tokens they come from, live adjustments, the element under a drawn mark, and where Play went.
        const cls=e=>String(e.getAttribute&&e.getAttribute('class')||'').trim().split(/\s+/).filter(Boolean)[0];
        const short=e=>{if(!e||e.nodeType!==1)return'';if(e.id)return'#'+e.id;const t=e.tagName.toLowerCase(),c=cls(e);if(c)return(t==='div'||t==='span'?'':t)+'.'+c;for(let a=e.parentElement;a&&a!==document.body&&a!==document.documentElement;a=a.parentElement){if(a.id)return'#'+a.id+' '+t;const ac=cls(a);if(ac)return'.'+ac+' '+t}return t};
        // A page is as wide as its frame: scrollbars take no room, as on a phone.
        const bare=document.createElement('style');bare.setAttribute('data-mason','bars');bare.textContent='html,body{scrollbar-width:none}html::-webkit-scrollbar,body::-webkit-scrollbar{display:none}';
        addEventListener('DOMContentLoaded',()=>document.documentElement.appendChild(bare));
        let props=[],picked=[],marks=[],probeEl=null;const orig={};
        const norm=(v,p)=>{if(!probeEl){probeEl=document.createElement('div');probeEl.style.display='none';probeEl.setAttribute('data-mason','1');document.documentElement.appendChild(probeEl)}try{probeEl.style.cssText='display:none';probeEl.style.setProperty(p,v);if(!probeEl.style.getPropertyValue(p))return null;return getComputedStyle(probeEl).getPropertyValue(p).trim()}catch(e){return null}};
        const rootTokens=()=>{const out={},cs=getComputedStyle(document.documentElement);const walk=rules=>{for(const r of rules){if(r.cssRules&&!r.style){walk(r.cssRules);continue}if(r.style&&/(^|,)\s*(:root|html)\s*($|,)/.test(r.selectorText||''))for(const n of r.style)if(n.startsWith('--'))out[n]=cs.getPropertyValue(n).trim()}};for(const sh of document.styleSheets){try{walk(sh.cssRules)}catch(e){}}return out};
        const info=e=>{const s=getComputedStyle(e),r=e.getBoundingClientRect(),tag=e.tagName.toLowerCase(),index=[...document.getElementsByTagName(tag)].indexOf(e),values={},from={},all=rootTokens();
          for(const p of props){values[p]=s.getPropertyValue(p).trim();for(const [n,tv] of Object.entries(all)){if(tv&&norm(tv,p)===values[p]){from[p]=n;break}}}
          return{selector:short(e),text:clip(e.innerText||e.getAttribute('alt')||'',40),tag,index,x:Math.round(r.left+scrollX),y:Math.round(r.top+scrollY),w:Math.round(r.width),h:Math.round(r.height),cx:r.left+r.width/2,cy:r.bottom,values,from,tokens:all}};
        const pickBox=document.createElement('div');pickBox.setAttribute('data-mason','1');pickBox.style.cssText='position:fixed;left:0;top:0;pointer-events:none;z-index:2147483646';
        function drawPicked(){pickBox.innerHTML='';if(!pickBox.isConnected)document.documentElement.appendChild(pickBox);for(const e of picked){if(!e.isConnected)continue;const r=e.getBoundingClientRect(),b=document.createElement('div');b.style.cssText='position:fixed;border:1.5px solid '+accent+';left:'+(r.left-3)+'px;top:'+(r.top-3)+'px;width:'+(r.width+6)+'px;height:'+(r.height+6)+'px;box-sizing:border-box';
          for(const [x,y] of [[0,0],[50,0],[100,0],[0,100],[50,100],[100,100],[0,50],[100,50]]){const k=document.createElement('div');k.style.cssText='position:absolute;width:7px;height:7px;margin:-4px 0 0 -4px;background:#fff;border:1.5px solid '+accent+';left:'+x+'%;top:'+y+'%;box-sizing:border-box';b.appendChild(k)}
          const tag=document.createElement('div');tag.textContent=short(e)+'  ·  '+Math.round(r.width)+'×'+Math.round(r.height);tag.style.cssText='position:absolute;left:calc(100% + 8px);top:50%;transform:translateY(-50%);white-space:nowrap;background:'+accent+';color:#fff;font:600 11px/1.2 Cascadia Mono,Consolas,monospace;padding:3px 6px;border-radius:3px';if(picked.length===1)b.appendChild(tag);pickBox.appendChild(b)}}
        let drag=null,band=null;
        const inside=(r,a)=>r.left>=a.left&&r.top>=a.top&&r.right<=a.right&&r.bottom<=a.bottom;
        const many=a=>[...document.body.querySelectorAll('*')].filter(e=>{if(e.closest('[data-mason]'))return false;const r=e.getBoundingClientRect();if(r.width<=0||r.height<=0||!inside(r,a))return false;const own=[...e.childNodes].some(n=>n.nodeType===3&&n.textContent.trim());return own||/^(img|svg|button|input|a|select|textarea)$/i.test(e.tagName)}).filter((e,i,all)=>!all.some(o=>o!==e&&o.contains(e))).slice(0,12);
        const pickNow=list=>{picked=list;drawPicked();P({select:1,items:list.map(info)})};
        addEventListener('mousedown',e=>{if(mode!=='select'||e.button!==0)return;drag={x:e.clientX,y:e.clientY};e.preventDefault()},true);
        addEventListener('mousemove',e=>{if(!drag)return;const x0=Math.min(drag.x,e.clientX),y0=Math.min(drag.y,e.clientY),w=Math.abs(e.clientX-drag.x),h=Math.abs(e.clientY-drag.y);if(w+h<6)return;if(!band){band=document.createElement('div');band.setAttribute('data-mason','1');band.style.cssText='position:fixed;pointer-events:none;z-index:2147483647;border:1px dashed '+accent+';background:rgba(79,107,237,.08)';document.documentElement.appendChild(band)}Object.assign(band.style,{left:x0+'px',top:y0+'px',width:w+'px',height:h+'px'})},true);
        addEventListener('mouseup',e=>{if(!drag)return;const d=drag;drag=null;if(band){const a=band.getBoundingClientRect();band.remove();band=null;const list=many(a);if(list.length)pickNow(list);e.preventDefault();e.stopPropagation();d.band=1;skip=1}},true);
        let skip=0;
        addEventListener('mouseover',e=>{if(mode&&mode!=='draw'&&!editing&&!drag)show(e.target)},true);
        addEventListener('click',e=>{if(skip){skip=0;e.preventDefault();e.stopPropagation();return}if(!mode||editing&&editing.contains(e.target))return;e.preventDefault();e.stopPropagation();show(null);const t=e.target;if(mode==='comment')P({pick:1,selector:sel(t),text:clip(t.innerText||t.getAttribute('alt')||'',80),description:desc(t),...at(t)});else if(mode==='edit')edit(t);else if(mode==='select')pickNow([t])},true);
        addEventListener('scroll',()=>{if(picked.length)drawPicked()},{passive:true});
        addEventListener('keydown',e=>{if(e.key==='Escape'&&!editing)P({esc:1})});
        const around=(x0,y0,x1,y1)=>{let e=document.elementFromPoint((x0+x1)/2,(y0+y1)/2);if(!e)return null;let best=e;for(let a=e;a&&a!==document.body&&a!==document.documentElement;a=a.parentElement){const r=a.getBoundingClientRect();if(r.left>=x0-24&&r.top>=y0-24&&r.right<=x1+24&&r.bottom<=y1+24)best=a;else break}return short(best)};
        const atPoint=(x,y)=>{const e=document.elementFromPoint(x,y);return e&&e!==document.body&&e!==document.documentElement?short(e):null};
        // design-canvas.md §6: Look's token values on this page. A wave eases them; a slider does not.
        let lookSet=[],easing=0;
        function applyLook(vars,ease){const root=document.documentElement;vars=vars||{};
          if(ease&&!matchMedia('(prefers-reduced-motion:reduce)').matches){let s=root.querySelector('style[data-mason="1"]');if(!s){s=document.createElement('style');s.setAttribute('data-mason','1');s.textContent='*,*::before,*::after{transition:color .45s,background-color .45s,border-color .45s,fill .45s,box-shadow .45s,font-size .45s,padding .45s,margin .45s,gap .45s,border-radius .45s!important}';root.appendChild(s)}clearTimeout(easing);easing=setTimeout(()=>s.remove(),700)}
          for(const n of lookSet)if(!(n in vars))root.style.removeProperty(n);
          lookSet=Object.keys(vars);for(const n of lookSet)root.style.setProperty(n,vars[n])}
        // §7: the parts pages share, measured at the page's own size. h is the height of its first screen.
        /*parts*/
        function measureParts(h){
          const W=innerWidth,Y=scrollY,box=e=>e.getBoundingClientRect(),round=v=>Math.round(v*10)/10;
          const seen=e=>{const r=box(e);return r.width>0&&r.height>0&&getComputedStyle(e).visibility!=='hidden'};
          const all=(root,q)=>[...root.querySelectorAll(q)].filter(seen),size=e=>parseFloat(getComputedStyle(e).fontSize);
          const title=all(document,'h1')[0],head=all(document,'header,nav,[role=banner],[role=navigation]').find(e=>{const r=box(e);return r.top+Y<24&&r.width>=W*.6&&r.height<h*.4&&!(title&&e.contains(title)&&size(title)>=32)});
          const foot=all(document,'footer,[role=contentinfo]').filter(e=>box(e).width>=W*.6).pop();
          const filled=e=>{const s=getComputedStyle(e);return s.backgroundImage!=='none'||!/^(transparent|rgba\(.*, 0\))$/.test(s.backgroundColor)};
          let button=null;
          for(let a=title&&title.parentElement;a&&a!==document.body&&a.tagName!=='MAIN'&&!button;a=a.parentElement)
            button=all(a,'button,a,[role=button]').filter(e=>filled(e)&&e.textContent.trim()&&box(e).top+Y<h&&!(head&&head.contains(e))).sort((x,y)=>box(y).width*box(y).height-box(x).width*box(x).height)[0]||null;
          return {title:title?round(size(title)):null,header:head?round(box(head).height):null,headerLinks:head?all(head,'a').length:0,footer:foot?round(box(foot).height):null,footerLinks:foot?all(foot,'a').length:0,button:button?round(box(button).height):null};
        }
        /*end parts*/
        // §8: how far the page runs past its right edge.
        let fits=0,fitting=0;
        function sayFits(){if(!fits||fitting)return;fitting=requestAnimationFrame(()=>{fitting=0;const e=document.documentElement;P({over:Math.max(0,Math.round(e.scrollWidth-e.clientWidth)),wide:innerWidth})})}
        addEventListener('resize',sayFits);
        const target=(e,el)=>{const k=el.tagName+'|'+[...document.getElementsByTagName(el.tagName)].indexOf(el);return k};
        function adjust(a,on){const el=document.getElementsByTagName(a.tag)[a.index];if(!el)return;const k=a.tag+'|'+a.index+'|'+a.prop;if(!(k in orig))orig[k]=el.style.getPropertyValue(a.prop);if(on)el.style.setProperty(a.prop,a.value);else{if(orig[k])el.style.setProperty(a.prop,orig[k]);else el.style.removeProperty(a.prop)}}
        addEventListener('message',ev=>{const d=ev.data||{};if(!d.mason)return;
          if('mode' in d){mode=d.mode||'';if(d.accent)accent=d.accent;if(d.props)props=d.props;if(box)box.style.borderColor=accent;show(null);if(mode!=='select'){picked=[];drawPicked()}document.documentElement.style.cursor=mode==='comment'?'crosshair':mode==='edit'?'text':mode==='select'?'default':''}
          if(d.knob){document.documentElement.style.setProperty(d.knob,d.value);set[d.knob]=1}
          if('look' in d)applyLook(d.look,d.ease);
          if(d.measure)document.fonts.ready.then(()=>requestAnimationFrame(()=>P({parts:measureParts(d.measure)})));
          if(d.fits){fits=1;sayFits()}
          if(d.reset){for(const k of Object.keys(set))document.documentElement.style.removeProperty(k)}
          if(typeof d.patch==='string'){const y=scrollY,doc=new DOMParser().parseFromString(d.patch,'text/html');document.head.innerHTML=doc.head.innerHTML;document.body.innerHTML=doc.body.innerHTML;scrollTo(0,y);requestAnimationFrame(grow)}
          if(typeof d.scrollTo==='number')scrollTo(0,d.scrollTo);
          if(d.measurePage&&document.body)P({pageHeight:Math.max(document.documentElement.scrollHeight,document.body.scrollHeight)});
          if(d.adjust){for(const k of Object.keys(orig)){const [tag,index,prop]=k.split('|');adjust({tag,index:+index,prop},false)}for(const a of d.adjust)if(d.show!==false)adjust(a,true);if(picked.length){drawPicked();P({select:1,items:picked.filter(e=>e.isConnected).map(info),refresh:1})}}
          if(d.unpick){picked=[];drawPicked()}
          if(d.pickTag){const el=document.getElementsByTagName(d.pickTag.tag)[d.pickTag.index];if(el)pickNow([el])}
          if(d.probe){const p=d.probe,pts=p.points||[];if(!pts.length)return;let x0=1e9,y0=1e9,x1=-1e9,y1=-1e9;for(const [x,y] of pts){x0=Math.min(x0,x);y0=Math.min(y0,y);x1=Math.max(x1,x);y1=Math.max(y1,y)}
            // The mark-naming rule (shared by the three platforms) runs on the host: every element the mark touches, with
            // its selector, its own words and its box, in the same coordinates as the points.
            const els=[];for(const e of document.body?document.body.querySelectorAll('*'):[]){if(els.length>=400)break;if(/^(script|style|template|head|meta|link)$/i.test(e.tagName))continue;const r=e.getBoundingClientRect();if(r.width<=0||r.height<=0||r.right<x0||r.left>x1||r.bottom<y0||r.top>y1)continue;
              const t=[...e.childNodes].filter(n=>n.nodeType===3).map(n=>n.textContent).join(' ').trim().replace(/\s+/g,' ').slice(0,80);els.push({s:short(e)||'',t,x:r.left,y:r.top,w:r.width,h:r.height})}
            P({probe:p.id,around:around(x0,y0,x1,y1),from:atPoint(pts[0][0],pts[0][1]),to:atPoint(pts[pts.length-1][0],pts[pts.length-1][1]),els})}
          if(d.grow)grow()});
        // design-live.md §0: how far the frame's content reaches, so the canvas shows it growing while it is drawn.
        function grow(){const b=document.body;if(!b)return;let m=0;for(const e of b.children){if(e.hasAttribute('data-mason')||e.tagName==='SCRIPT'||e.tagName==='STYLE')continue;const r=e.getBoundingClientRect();if(r.height>0)m=Math.max(m,r.bottom+scrollY)}P({grow:Math.ceil(m)})}
        let st=0;addEventListener('scroll',()=>{clearTimeout(st);st=setTimeout(()=>P({scroll:Math.round(scrollY)}),120)},{passive:true});
        const h=/[#&]y=(\d+)/.exec(location.hash);if(h)addEventListener('load',()=>scrollTo(0,+h[1]));
        addEventListener('load',()=>{P({nav:decodeURIComponent(location.pathname.replace(/^\//,''))});grow();
          // Report the document at its own width. Ignore the resize caused by expanding the preview
          // itself (e.g. a 100vh hero followed by a footer must not cause a feedback loop).
          let viewport=innerHeight,last=0;
          const measure=()=>{
            const height=Math.max(document.documentElement.scrollHeight,document.body.scrollHeight);
            if(viewport===innerHeight&&height!==last)P({pageHeight:height});
            viewport=innerHeight;last=height;
          };
          measure();
          const size=new ResizeObserver(measure);size.observe(document.body);size.observe(document.documentElement);
          document.fonts.ready.then(measure);
        });
        })();
        """;

    /// <summary>Mason's canvas page. The host posts {frames, cards, view, busy, cardSize, focus, zoom, mode, pins, drawing (path → caption),
    /// patch, reload, knob, reset, theme, checks, links, props, adjust, unpick, marks, clearMarks, tool, history, play}
    /// and hears {ready, cardSize, drawMissing, zoom, focus, pick, edit, keep, scroll, issues, select, marks, version, played, play, tool, esc}.
    /// With ?thumb in its address it shows one frame without captions (the thread's live thumbnail, design-live.md §0).</summary>
    public static string Page() => CanvasHtml;

    const string CanvasHtml = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        :root{--ink:#222;--muted:#666;--accent:#4f6bed;--on-accent:#fff;--line:#ddd;--card:#fff;--bg:transparent;--warn:#c42b1c;--ok:#0f7b0f;--font:'Segoe UI Variable Text','Segoe UI',sans-serif}
        html,body{margin:0;height:100%;overflow:hidden;background:var(--bg);font-family:var(--font);color:var(--ink);user-select:none}
        #stage{position:absolute;inset:0;overflow:hidden;cursor:default}#stage.panning{cursor:grabbing}
        #world{position:absolute;left:0;top:0;transform-origin:0 0}
        .frame{position:absolute}
        .sheet{position:absolute;left:0;top:0;background:#fff;box-shadow:0 1px 2px rgba(0,0,0,.18),0 6px 24px rgba(0,0,0,.10);border-radius:2px;overflow:hidden}
        .sheet iframe{border:0;display:block;background:#fff}
        .catch{position:absolute;inset:0;cursor:pointer}
        .focused .catch,.picking .catch{display:none}
        .writing{position:absolute;inset:0;display:none;align-items:center;justify-content:center;font:13px/1.3 'Segoe UI Variable Text','Segoe UI',sans-serif;font-size:calc(13px / var(--z,1));color:#6b7280;pointer-events:none;z-index:2;text-align:center}
        body.thumb .writing{font-size:calc(9px / var(--z,1))}
        .frame.drawing .sheet{outline:2px solid var(--accent);outline-offset:2px}
        .frame.picked .sheet{outline:2px solid var(--accent);outline-offset:0}
        .label{position:absolute;left:0;white-space:nowrap;color:var(--muted);transform-origin:0 0;display:flex;gap:8px;align-items:center}
        .overview .sheet{transition:none;border-radius:calc(4px / var(--scale))}
        .source .sheet{outline:calc(1.5px / var(--scale)) solid var(--accent);outline-offset:calc(2px / var(--scale))}
        .overview .label{height:22px;font-weight:600;color:var(--ink)}
        .overview .label span:first-child,.warnline{overflow:hidden;text-overflow:ellipsis}
        .overview .label button.routes{flex-shrink:0;margin-left:auto;padding:2px 4px;border:0;background:none;color:var(--muted);font-weight:400}
        .overview .label button.routes:hover{background:var(--card);color:var(--accent)}
        .overview .label button.issues{margin-left:auto}
        .label .drawing{color:var(--accent)}
        .label button{font:inherit;border:1px solid var(--line);background:var(--card);color:var(--ink);border-radius:6px;padding:2px 10px;cursor:pointer}
        .label button.primary{background:var(--accent);border-color:var(--accent);color:var(--on-accent)}
        .pin{position:absolute;width:22px;height:22px;margin:-11px 0 0 -11px;border-radius:11px;background:var(--accent);color:var(--on-accent);font-size:12px;font-weight:600;display:flex;align-items:center;justify-content:center;box-shadow:0 1px 4px rgba(0,0,0,.3);transform-origin:50% 50%;pointer-events:none}
        .hidden{display:none!important}
        .sheet{transition:height .18s ease-out}
        .frame.drawing .sheet::after{content:'';position:absolute;left:-35%;top:0;height:3px;width:35%;background:var(--accent);animation:bar 1.2s linear infinite;z-index:4}
        @keyframes bar{from{left:-35%}to{left:100%}}
        .spin{display:inline-block;width:9px;height:9px;border:2px solid var(--accent);border-right-color:transparent;border-radius:50%;animation:spin .8s linear infinite}
        @keyframes spin{to{transform:rotate(360deg)}}
        /* design-canvas.md §2, §4 and §5: headings, reserved places, what a page can still be drawn at, and moving cards. */
        .board .frame{transition:left .5s cubic-bezier(.2,.8,.2,1),top .5s cubic-bezier(.2,.8,.2,1),transform .5s cubic-bezier(.2,.8,.2,1)}
        .board .sheet{transition:height .5s cubic-bezier(.2,.8,.2,1)}
        .still .frame,.still .sheet,.still .gh{transition:none!important}
        .more{position:absolute;left:0;right:0;bottom:0;height:calc(22px / var(--scale,1));background:linear-gradient(transparent,rgba(0,0,0,.38));opacity:0;transition:opacity .2s;pointer-events:none}
        .frame.long .more{opacity:1}.frame.long:hover .more{opacity:0}
        .board .frame:hover .sheet{outline:calc(2px / var(--scale)) solid var(--accent);outline-offset:0}
        .board .untitled>.label{justify-content:flex-end}.board .untitled>.label>:not(.issues){display:none}.board .untitled>.label>*{margin-left:0!important}
        .gh{position:absolute;left:0;top:0;height:24px;display:flex;align-items:baseline;gap:9px;white-space:nowrap;font-size:12.5px;color:var(--muted);transition:transform .5s cubic-bezier(.2,.8,.2,1)}
        .gh b{font-size:14.5px;font-weight:600;color:var(--ink);overflow:hidden;text-overflow:ellipsis}
        .gh button{font:inherit;border:0;background:none;color:var(--accent);padding:1px 4px;border-radius:4px;cursor:pointer}.gh button:hover{text-decoration:underline}
        .place,.slot{position:absolute;box-sizing:border-box;border:1.5px dashed var(--line);border-radius:4px;color:var(--muted);font:12.5px/1.3 var(--font);display:flex;align-items:center;justify-content:center;text-align:center;background:none;padding:4px}
        .slot:not(:disabled){cursor:pointer}.slot:not(:disabled):hover{border-color:var(--accent);color:var(--accent)}
        .gh button:focus-visible,.slot:focus-visible{outline:2px solid var(--accent);outline-offset:1px}
        .place span{position:absolute;left:0;right:0;top:-26px;text-align:left;font-weight:600;color:var(--ink);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .untitled.place span{display:none}
        #bar{position:absolute;right:3px;top:0;width:8px;border-radius:4px;background:var(--muted);opacity:.45;display:none}#bar:hover,#bar.on{opacity:.8}
        /* §7 a page that differs, §8 the handle that stretches a page, and the group's other pages under an open one. */
        .board .odd .sheet{outline:calc(2px / var(--scale)) solid var(--warn);outline-offset:0}
        #grip{position:absolute;width:12px;height:72px;margin-top:-36px;border-radius:6px;background:var(--accent);opacity:.55;cursor:ew-resize;display:none;touch-action:none}
        #grip::before{content:'';position:absolute;inset:-12px -8px}#grip:hover,#grip.on,#grip:focus-visible{opacity:1}#grip:focus-visible{outline:2px solid var(--ink);outline-offset:2px}
        .film .label,.film .warnline,.film .ink,.film .pin{display:none!important}
        .film .sheet{transition:none;border-radius:calc(4px / var(--scale))}.film:hover .sheet{outline:calc(2px / var(--scale)) solid var(--accent)}
        @media(prefers-reduced-motion:reduce){.board .frame,.board .sheet,.gh,.sheet iframe{transition:none!important}}
        .label .off{color:var(--warn)}.label .ok{color:var(--ok)}.label .muted{color:var(--muted)}
        .label button.issues{border:0;background:none;color:var(--warn);padding:0;text-decoration:underline;text-decoration-style:dotted;text-underline-offset:3px}
        .warnline{position:absolute;left:0;white-space:nowrap;color:var(--warn);transform-origin:0 0;font-size:12px}
        .missing{position:absolute;border:calc(1.5px / var(--z,1)) dashed var(--warn);border-radius:2px;color:var(--warn);background:color-mix(in srgb,var(--warn) 7%,transparent);display:flex;align-items:center;justify-content:center}
        .missing span{transform-origin:50% 50%;white-space:nowrap;font-family:'Cascadia Mono',Consolas,monospace;font-size:13px}
        #over{position:absolute;left:0;top:0;width:100%;height:100%;pointer-events:none;overflow:visible}
        .ink{position:absolute;left:0;top:0;z-index:3;pointer-events:none;overflow:visible}
        .inking .ink{pointer-events:auto;cursor:crosshair}
        .inking.erasing .ink{cursor:pointer}
        #strip{position:absolute;left:0;right:0;bottom:0;background:var(--card);border-top:1px solid var(--line);padding:8px 14px 10px;display:none}
        #strip .head{font-size:12px;color:var(--muted);margin-bottom:6px}
        #strip .tiles{display:flex;gap:10px;overflow-x:auto;padding-bottom:2px}
        .tile{flex:0 0 auto;width:112px;cursor:pointer;font-size:11px;color:var(--muted)}
        .tile .pic{position:relative;width:112px;height:70px;border:1px solid var(--line);border-radius:4px;overflow:hidden;background:#fff}
        .tile.on .pic{outline:2px solid var(--accent);outline-offset:1px}
        .tile iframe{border:0;transform-origin:0 0;pointer-events:none;background:#fff}
        .tile .badge{position:absolute;left:4px;top:4px;background:var(--accent);color:var(--on-accent);border-radius:3px;padding:0 5px;font-size:10px;font-weight:600}
        .tile .req{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;margin-top:1px}
        .tile .name{color:var(--ink);font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .tile .name::before{content:'';display:inline-block;width:7px;height:9px;margin-right:4px;background:var(--accent);clip-path:polygon(0 0,100% 0,100% 100%,50% 70%,0 100%)}
        #play{position:absolute;inset:0;display:none;flex-direction:column;background:var(--bg)}
        #play .bar{display:flex;align-items:center;gap:12px;padding:8px 12px;font-size:13px}
        #play .bar button{font:inherit;border:1px solid var(--line);background:var(--card);color:var(--ink);border-radius:6px;padding:3px 10px;cursor:pointer}
        #play .bar .title{font-weight:600}#play .bar .esc{margin-left:auto;color:var(--muted);font-size:12px}
        #play .body{flex:1;position:relative;overflow:hidden}
        #play .sheet{transition:none}
        #play .foot{display:flex;align-items:center;gap:14px;padding:8px 14px;font-size:12px;color:var(--muted)}
        #play .trail{color:var(--ink)}#play .dots{display:flex;gap:6px}#play .dots i{width:7px;height:7px;border-radius:4px;background:var(--line)}#play .dots i.on{background:var(--accent)}
        #play .hint{margin-left:auto}
        body.thumb .label,body.thumb .warnline,body.thumb .pin,body.thumb #over,body.thumb .missing{display:none!important}
        body.thumb .sheet{box-shadow:none;border-radius:0}
        </style></head><body><div id="stage"><div id="world"></div><svg id="over"></svg><div id="bar"></div><div id="grip" role="slider" tabindex="0"></div><div id="strip"><div class="head"></div><div class="tiles"></div></div></div>
        <div id="play"><div class="bar"><button class="back"></button><span class="title"></span><span class="esc"></span></div><div class="body"></div><div class="foot"><span class="trail"></span><span class="dots"></span><span class="hint"></span></div></div><script>
        (()=>{const stage=document.getElementById('stage'),world=document.getElementById('world');
        let frames=[],focus=null,mode='',z=1,px=40,py=40,pins=[],drawing={},writing={},patches={},versions={},scrolls={},variantsOf=null,boxes={},views={},fitted=false,keepLabel='Keep this one';
        // design-live.md: check captions (§1), grown heights while drawing and whether the user moved the canvas (§0),
        // links (§8), selection properties (§3), marks and the draw tool (§7), the history strip (§5) and Play (§8).
        let checks={},grown={},moved=false,following=null,links=[],start=null,props=[],marks={},tool='pen',history=null,shownVersion={},play=null,missingBoxes={};
        const thumb=location.search.indexOf('thumb')>=0;if(thumb)document.body.classList.add('thumb');
        const over=document.getElementById('over'),strip=document.getElementById('strip'),playEl=document.getElementById('play');
        const NS='http://www.w3.org/2000/svg',mk=(t,a)=>{const e=document.createElementNS(NS,t);for(const [k,v] of Object.entries(a||{}))e.setAttribute(k,v);return e};
        const post=m=>{try{window.chrome.webview.postMessage(m)}catch(e){}};
        /*board*/
        // design-canvas.md §2 and §3, the reference for all platforms: where each card goes in By size and By page.
        // cards: {path,w,h,group,unit,page,size,title,waiting}, in canvas order. zoom is a percentage, or null for automatic.
        function board(cards,view,width,height,zoom){
          const PAD=24,GAP=20,HEAD=30,LAB=28,SIZES=['Desktop','Tablet','Phone'];
          const W=Math.max(160,width-PAD*2),ratio=c=>c.w/c.h;
          const pages=new Map(),groups=new Map();
          for(const c of cards){
            if(!groups.has(c.group))groups.set(c.group,[]);groups.get(c.group).push(c);
            if(c.page!=null){if(!pages.has(c.page))pages.set(c.page,[]);pages.get(c.page).push(c)}
          }
          // A reserved place takes a card's room but is not counted.
          const drawn=[...pages.values()].filter(l=>l.some(c=>!c.waiting)).length;
          const sizes=SIZES.filter(s=>cards.some(c=>c.size===s));
          // Columns that fit at about the wanted width; one more when that leaves fewer holes in the last row.
          const columns=(n,want,gap)=>{
            const c=Math.max(1,Math.floor((W+gap)/(want+gap))),holes=t=>(t-n%t)%t;
            if(n<=c)return n;
            return (W+gap)/(c+1)-gap>=want*.72&&holes(c+1)<holes(c)?c+1:c;
          };
          function arrange(zoom){
            const boxes={},heads=[],slots=[],H0=225*zoom/100;
            // Groups one after another; those that fit on one row share a shelf.
            function shelves(list,y){
              let x=0,row=0;
              for(const [group,all] of list){
                const size=all[0].size,wide=size==='Desktop',H=wide?H0:Math.max(H0,215),big=Math.max(...all.map(ratio));
                const asp=c=>size?big:ratio(c),n=all.length,have=all.filter(c=>!c.waiting).length;
                const lack=size&&sizes.length>1?drawn-have:0;
                const head={key:group,title:group,count:have,unit:all[0].unit,of:lack?drawn:0,draw:lack?size:null};
                const run=(list,h)=>list.reduce((s,c)=>s+h*asp(c)+GAP,-GAP);
                // Three or more slides that would take over half the row become a sheet two rows deep.
                const sheet=all[0].unit==='slide'&&n>2&&run(all,H)>W*.55,h=sheet?(H-LAB-16)/2:H,across=sheet?Math.ceil(n/2):n;
                let line=0;for(let i=0;i<n;i+=across)line=Math.max(line,run(all.slice(i,i+across),h));
                if(line>W||(wide&&n>2)){
                  if(x){y+=row+34;x=0;row=0}
                  const cols=columns(n,Math.max(150,H*big*(size==='Phone'?.8:1)),GAP),w=Math.min((W-(cols-1)*GAP)/cols,H*big*1.7),ch=w/big;
                  heads.push({...head,x:0,y});
                  all.forEach((c,i)=>boxes[c.path]={x:i%cols*(w+GAP),y:y+HEAD+LAB+Math.floor(i/cols)*(ch+LAB+16),w,h:ch});
                  y+=HEAD+LAB+Math.ceil(n/cols)*(ch+LAB+16)+4;
                }else{
                  const need=Math.max(line,lack?250:160);
                  if(x&&x+need>W){y+=row+34;x=0}
                  heads.push({...head,x,y});
                  let cx=x;
                  all.forEach((c,i)=>{
                    if(i%across===0)cx=x;
                    const w=h*asp(c);boxes[c.path]={x:cx,y:y+HEAD+LAB+Math.floor(i/across)*(h+LAB+16),w,h};cx+=w+GAP;
                  });
                  x+=need+44;row=HEAD+LAB+H;
                }
              }
              return y+(x?row:0);
            }
            let bottom=18;
            if(view==='page'&&pages.size){
              const IN=10,OUT=30,asp=s=>Math.max(...cards.filter(c=>c.size===s).map(ratio)),k=sizes.length;
              const unit=sizes.reduce((s,z)=>s+asp(z),0),n=pages.size,cols=columns(n,Math.max(150,H0*.82*unit+IN*(k-1)),OUT);
              const set=Math.min((W-(cols-1)*OUT)/cols,H0*1.7*unit+IN*(k-1)),h=(set-IN*(k-1))/unit;
              [...pages].forEach(([page,all],i)=>{
                let x=i%cols*(set+OUT);const y=bottom+Math.floor(i/cols)*(h+58);
                heads.push({key:'page:'+page,title:all[0].title,count:0,unit:'',of:0,draw:null,x,y});
                for(const s of sizes){
                  const w=h*asp(s),c=all.find(c=>c.size===s);
                  if(c)boxes[c.path]={x,y:y+HEAD+2,w,h};else slots.push({page,size:s,x,y:y+HEAD+2,w,h});
                  x+=w+IN;
                }
              });
              bottom+=Math.ceil(n/cols)*(h+58)+8;
              const rest=[...groups].filter(([,all])=>!all[0].size);
              if(rest.length)bottom=shelves(rest,bottom);
            }else bottom=shelves([...groups],bottom);
            for(const b of [...Object.values(boxes),...heads,...slots])b.x+=PAD;
            return {boxes,heads,slots,height:bottom+30,zoom};
          }
          if(zoom)return arrange(zoom);
          // Automatic: the largest cards that show every group without scrolling.
          for(let z=150;z>62;z-=4){const all=arrange(z);if(all.height<=height+6)return all}
          return arrange(62);
        }
        /*end board*/
        const phone=f=>f.w<600&&f.kind!=='svg';
        const overview=()=>!thumb&&!focus&&!variantsOf;
        let view='size',size=null,busy=false,lastSize=0,cards=[],laid=null,top=0;
        // By size and By page: cards in screen pixels, one height to a row, scrolled up and down.
        let onBoard=false;
        const cardOf=path=>cards.find(c=>c.path===path);
        // A folder's frames are a deck unless they are pages at a size, such as phone/home.html.
        const slide=f=>{const c=cardOf(f.path);return c?c.unit==='slide':!!f.deck};
        // §6 Look: the token values shown and not kept. §7: the pages that differ, while the list is open.
        let look={},before=false,looking=0,odd=[],waves=[];
        // §8: the open page at another width. film: the group's other pages, along the bottom.
        let wide=null,film=false,gripWord='';
        const FILM=88;
        const groupOf=path=>{const c=cardOf(path);return c?cards.filter(x=>x.group===c.group&&!x.waiting&&frames.some(f=>f.path===x.path)):[]};
        let pendingLayout=0,flow=false,source=null,edges=[],fitScale=1;
        const heights=new Map();
        const candidates=()=>frames.filter(f=>variantsOf?(f.path===variantsOf||f.variantOf===variantsOf):focus?f.path===focus:!f.variantOf);
        function routes(path,list){
          const seen=new Set([path]);
          return links.filter(l=>{
            if(l.from!==path||seen.has(l.to)||(!l.missing&&!list.some(f=>f.path===l.to)))return false;
            seen.add(l.to);return true;
          });
        }
        function heightOf(f){
          if(drawing[f.path]!==undefined&&grown[f.path])return Math.max(120,Math.min(f.h,grown[f.path]));
          return overview()&&!slide(f)&&f.kind!=='svg'?Math.max(f.h,heights.get(f.path)||0):f.h;
        }
        function layout(){
          boxes={};missingBoxes={};edges=[];
          onBoard=false;if(overview()&&!flow){layoutBoard();return}
          const list=candidates();
          if(!list.length)return;
          const W=Math.max(200,stage.clientWidth-48),H=Math.max(180,stage.clientHeight-48);
          const first=list.find(f=>f.path===start);
          if(first&&overview()&&!first.deck)list.unshift(...list.splice(list.indexOf(first),1));
          if(overview()&&flow){
            const root=list.find(f=>f.path===source&&routes(f.path,list).length)||list.find(f=>routes(f.path,list).length)||list[0];
            source=root.path;edges=routes(source,list);
            if(edges.length)layoutFlow(root,list,W,H);else layoutBoard();
            return;
          }
          fitScale=1;
          let x=0,y=0,row=0;
          for(const f of list){
            if(x&&x+f.w>3200.1){y+=row+184;x=0;row=0}
            boxes[f.path]={x,y,k:1};x+=f.w+120;row=Math.max(row,heightOf(f));
          }
          film=false;
          if(!thumb&&focus&&!variantsOf&&!history&&!looking&&stage.clientHeight>420)layoutFilm();
        }
        // The pages before and after the open one that fit in one row, in canvas order.
        function layoutFilm(){
          const all=groupOf(focus),at=all.findIndex(c=>c.path===focus);if(at<0||all.length<2)return;
          const H=64,GAP=10,W=stage.clientWidth-48,wide=c=>H*Math.min(1.8,Math.max(.4,c.w/c.h)),list=[];
          let used=-GAP,a=at-1,b=at+1;
          const add=(c,front)=>{if(used+GAP+wide(c)>W)return false;used+=GAP+wide(c);front?list.unshift(c):list.push(c);return true};
          while(a>=0||b<all.length){let any=false;if(b<all.length&&add(all[b],false)){b++;any=true}if(a>=0&&add(all[a],true)){a--;any=true}if(!any)break}
          let x=(stage.clientWidth-used)/2;
          for(const c of list){boxes[c.path]={film:true,sx:x,k:wide(c)/c.w,w:wide(c),h:H};x+=wide(c)+GAP}
          film=list.length>0;
        }
        function placeFilm(){
          const f=film&&frames.find(f=>f.path===focus),H=stage.clientHeight,clear=f&&boxes[focus]&&py+(boxes[focus].y+f.h)*z<=H-FILM+16;
          for(const v of Object.values(views)){
            const p=boxes[v.f.path];v.el.classList.toggle('film',!!(p&&p.film));if(!p||!p.film)continue;
            v.el.classList.toggle('hidden',!clear);v.el.style.setProperty('--scale',p.k);
            v.el.style.left=(p.sx-px)/z+'px';v.el.style.top=(H-FILM+12-py)/z+'px';v.el.style.transform='scale('+p.k/z+')';
          }
        }
        function layoutBoard(){
          onBoard=true;laid=board(cards,view,stage.clientWidth,stage.clientHeight,size);
          for(const f of frames){const b=laid.boxes[f.path];if(b)boxes[f.path]={x:b.x,y:b.y,k:b.w/f.w,w:b.w,h:b.h}}
        }
        function layoutFlow(root,list,W,H){
          const lane=Math.min(260,Math.max(112,W*.28)),available=Math.max(180,W-lane);
          const rh=heightOf(root),targets=edges.map(l=>list.find(f=>f.path===l.to));
          // Fit the whole stack at a common width, preserving every destination's aspect ratio.
          const aspect=targets.reduce((sum,f)=>sum+(f?heightOf(f)/f.w:.4),0);
          const targetWidth=Math.min(available*.42,Math.max(116,(H-edges.length*52)/aspect));
          fitScale=Math.min(1,available*.58/root.w,Math.max(148/root.w,(H-40)/rh));
          const s=fitScale,tx=root.w*s+lane;
          let y=0;
          edges.forEach((l,i)=>{
            const f=targets[i],w=f?f.w:180,h=f?heightOf(f):72;
            const k=Math.min(1,targetWidth/w);
            const p={x:tx/s,y:y/s,k:k/s,w:w*k/s,h:h*k/s};
            if(f)boxes[f.path]=p;else missingBoxes[l.to]=p;
            y+=Math.max(56,h*k)+52;
          });
          const delta=(y-52-rh*s)/2;
          if(delta<0)for(const p of [...Object.values(boxes),...Object.values(missingBoxes)])p.y-=delta/s;
          boxes[source]={x:0,y:Math.max(0,delta/s),k:1};
        }
        function apply(){
          if(onBoard)scrollBoard(top);drawBar();
          world.style.transform='translate('+px+'px,'+py+'px) scale('+z+')';
          document.documentElement.style.setProperty('--z',z);
          for(const v of Object.values(views)){
            const p=boxes[v.f.path];if(!p||p.film)continue;
            const scale=z*p.k,width=v.f.w*scale;
            v.el.style.setProperty('--scale',scale);
            for(const el of [v.lab,v.warn,...v.sheet.querySelectorAll('.pin')])el.style.transform='scale('+(1/scale)+')';
            v.lab.style.fontSize='12px';v.lab.style.maxWidth=v.warn.style.maxWidth=overview()?width+'px':'';
            v.lab.style.width=overview()?width+'px':'';
            if(overview()&&v.lab.firstChild&&drawing[v.f.path]===undefined){
              const label=onBoard?titleOf(v.f):width<130?v.f.name.replace(/\.html?$/i,''):v.f.name;
              if(v.lab.firstChild.textContent!==label)v.lab.firstChild.textContent=label;
            }
            if(overview()){
              v.lab.style.top=(-30/scale)+'px';
              v.lab.style.visibility=!onBoard&&(width<60||z<fitScale*.5)?'hidden':'';
              v.warn.style.visibility=v.lab.style.visibility;
            }else v.lab.style.visibility=v.warn.style.visibility='';
            v.warn.style.top=((p.h?p.h/p.k:heightOf(v.f))+5/scale)+'px';
          }
          for(const el of world.querySelectorAll('.missing span'))el.style.transform='scale('+(1/z)+')';
          placeFilm();placeGrip();drawLinks();post({zoom:Math.round(z*100)})
        }
        const stretchable=()=>{const f=focus&&!thumb&&!variantsOf&&!mode&&!history&&!play&&frames.find(f=>f.path===focus),c=f&&cardOf(f.path);return f&&c&&c.size&&f.kind!=='svg'&&drawing[f.path]===undefined?f:null};
        const grip=document.getElementById('grip');
        function placeGrip(){const f=stretchable(),p=f&&boxes[f.path];grip.style.display=p?'block':'none';if(!p)return;
          grip.style.left=Math.min(stage.clientWidth-16,px+f.w*z+8)+'px';const top=Math.max(0,py),end=Math.min(stage.clientHeight-(film?FILM:looking),py+f.h*z);grip.style.top=(top+end)/2+'px';
          grip.setAttribute('aria-label',gripWord);grip.setAttribute('aria-valuemin',320);grip.setAttribute('aria-valuemax',Math.max(1440,f.own||f.w));grip.setAttribute('aria-valuenow',f.w)}
        function stretch(w){
          const f=stretchable();if(!f)return;f.own=f.own||f.w;w=Math.round(Math.min(Math.max(1440,f.own),Math.max(320,w)));
          for(const s of [390,834,1440])if(Math.abs(w-s)<14)w=s;
          f.w=w;wide=w===f.own?null:{path:f.path,w};const v=views[f.path];v.over=0;caption(f,v.lab);v.sheet.style.width=v.fr.style.width=w+'px';
          z=Math.min(z,(stage.clientWidth-64)/w);px=(stage.clientWidth-w*z)/2;apply();
        }
        function unstretch(){for(const f of frames)if(f.own){f.w=f.own;delete f.own}wide=null}
        grip.addEventListener('pointerdown',e=>{const f=stretchable();if(!f)return;e.stopPropagation();e.preventDefault();grip.focus();grip.setPointerCapture(e.pointerId);grip.classList.add('on');const x=e.clientX,w=f.w,k=z;
          grip.onpointermove=m=>stretch(w+(m.clientX-x)*2/k);grip.onpointerup=grip.onpointercancel=()=>{grip.onpointermove=grip.onpointerup=grip.onpointercancel=null;grip.classList.remove('on');render();fit()}});
        grip.addEventListener('dblclick',()=>{unstretch();render();fit()});
        grip.addEventListener('keydown',e=>{const f=stretchable(),by={ArrowLeft:-20,ArrowDown:-20,ArrowRight:20,ArrowUp:20}[e.key];if(!f||!by)return;e.preventDefault();e.stopPropagation();
          stretch(f.w+by);render();fit()});
        function sendLook(v,ease){try{v.fr.contentWindow.postMessage({mason:1,look:before?{}:look,ease:!!ease},'*')}catch(e){}}
        // A change of look starts at the frame nearest the middle of the canvas and spreads outwards.
        function showLook(wave){
          waves.forEach(clearTimeout);waves=[];const s=stage.getBoundingClientRect();
          for(const v of Object.values(views)){
            const r=v.sheet.getBoundingClientRect(),far=Math.hypot(r.x+r.width/2-s.x-s.width/2,r.y+r.height/2-s.y-s.height/2);
            if(wave)waves.push(setTimeout(()=>sendLook(v,true),Math.min(700,far*.8)));else sendLook(v,false);
          }
        }
        const measure=v=>{if(!overview()||Object.keys(look).length||drawing[v.f.path]!==undefined||shownVersion[v.f.path])return;const c=cardOf(v.f.path);if(c&&c.size)try{v.fr.contentWindow.postMessage({mason:1,measure:v.f.h},'*')}catch(e){}};
        function drawLinks(){
          over.replaceChildren();if(!edges.length||play)return;
          const a=boxes[source],f=views[source].f;
          let previous=-Infinity;
          edges.forEach((l,i)=>{
            const b=boxes[l.to]||missingBoxes[l.to];
            const x=px+(a.x+f.w)*z,y=py+(a.y+heightOf(f)*(.2+.6*(i+.5)/edges.length))*z;
            const X=px+b.x*z,Y=py+(b.y+b.h/2)*z,mid=(x+X)/2;
            const color=l.missing?'var(--warn)':'var(--accent)';
            over.appendChild(mk('path',{d:'M'+x+' '+y+' C'+mid+' '+y+' '+mid+' '+Y+' '+X+' '+Y,
              fill:'none',stroke:color,'stroke-width':1.75,'stroke-dasharray':l.missing?'5 4':'none'}));
            for(const [cx,cy] of [[x,y],[X,Y]])over.appendChild(mk('circle',{cx,cy,r:4,fill:color,stroke:'var(--card)'}));
            const cy=(y+Y)/2;
            if(X-x<80||cy-previous<28||z<fitScale*.5)return;
            const t=mk('text',{x:mid,y:cy+4,'text-anchor':'middle','font-size':12,fill:'var(--ink)'});
            t.textContent=(l.text||l.to.split('/').pop()).replace(/&amp;/g,'&');
            over.appendChild(t);
            if(t.getComputedTextLength()>X-x-40)t.textContent=l.to.split('/').pop().replace(/\.html?$/i,'');
            if(t.getComputedTextLength()>X-x-40){t.remove();return}
            const r=t.getBBox();
            over.insertBefore(mk('rect',{x:r.x-8,y:cy-11,width:r.width+16,height:22,fill:'var(--card)',stroke:'var(--line)',rx:5}),t);
            previous=cy;
          });
        }
        // §0: keep the frame being drawn in view as it grows, until the user scrolls the canvas themselves.
        function follow(){if(moved||thumb||!following)return;const f=frames.find(x=>x.path===following),p=f&&boxes[f.path];if(!p)return;if(onBoard){if(p.y-50<top||p.y+p.h+30>top+stage.clientHeight)scrollBoard(p.y-60);apply();return}const W=stage.clientWidth,H=stage.clientHeight,h=heightOf(f);
          if(f.w*z>W-48){z=Math.max(.05,(W-48)/f.w)}const left=px+p.x*z,right=left+f.w*z;if(left<24||right>W-24)px=(W-f.w*z)/2-p.x*z;const top=py+p.y*z,bottom=py+(p.y+h+40)*z;if(top<24&&bottom-top<H-48)py=24-p.y*z;else if(bottom>H-24)py-=bottom-(H-24);apply()}
        function bounds(){
          const rects=frames.filter(f=>boxes[f.path]&&!boxes[f.path].film).map(f=>{const p=boxes[f.path];return {...p,w:f.w*p.k,h:heightOf(f)*p.k}});
          rects.push(...Object.values(missingBoxes));if(!rects.length)return null;
          return {x:0,y:0,w:Math.max(...rects.map(p=>p.x+p.w)),h:Math.max(...rects.map(p=>p.y+p.h))};
        }
        function fit(){
          if(onBoard){moved=false;scrollBoard(0);apply();return}
          const r=bounds();if(!r)return;
          const W=stage.clientWidth||800,H=(stage.clientHeight||600)-(strip.style.display==='block'?strip.offsetHeight:0)-looking,pad=thumb?0:48;
          moved=false;
          // Above the row of pages: the open page as large as fits, with its caption under it.
          if(film){z=Math.min(1,(W-96)/r.w,(H-FILM-60)/r.h);px=(W-r.w*z)/2;py=24;apply();return}
          z=overview()?fitScale:Math.min(1,Math.max(.02,Math.min((W-pad*2)/r.w,(H-pad*2)/(r.h+(thumb?0:40)))));
          px=Math.max(thumb?0:24,(W-r.w*z)/2);
          py=thumb?0:overview()?(edges.length?Math.max(52,(H-r.h*z)/2):52):Math.max(24,(H-r.h*z)/2);
          apply()
        }
        function actual(){moved=true;const r=bounds();if(!r)return;const W=stage.clientWidth;z=1;px=Math.max(24,(W-r.w)/2)-r.x;py=24-r.y;apply()}
        function src(f,i){const v=versions[f.path]||0,y=overview()?0:scrolls[f.path]||0,old=shownVersion[f.path];return f.origin+'/'+f.path.split('/').map(encodeURIComponent).join('/')+'?v='+v+(old?'&version='+encodeURIComponent(old):'')+(y?'#y='+y:'')}
        const titleOf=f=>{const c=onBoard&&cardOf(f.path);return c?c.title:f.name};
        function caption(f,lab){lab.textContent='';const name=document.createElement('span');
          if(overview()&&drawing[f.path]===undefined){
            const out=routes(f.path,candidates()),c=checks[f.path];
            name.textContent=titleOf(f);
            lab.title=f.name+' · '+f.w+'×'+heightOf(f)+(c?' · '+c.text:'');lab.appendChild(name);
            if(c&&c.state==='issues'){
              const b=document.createElement('button');b.className='issues';b.textContent=c.text;
              b.onclick=()=>{const r=b.getBoundingClientRect();post({issues:f.path,cx:r.left,cy:r.bottom})};lab.appendChild(b);
            }else if(c&&(c.state==='active'||c.state==='stale')){
              const note=document.createElement('span');note.className=c.state==='active'?'drawing':'muted';note.style.marginLeft='auto';note.textContent=c.text;lab.appendChild(note);
            }
            if(out.length&&(!flow||source!==f.path)){
              const b=document.createElement('button');b.className='routes';b.textContent=out.length+(out.length===1?' link':' links');
              b.title='Show links from '+f.name;b.onclick=()=>post({flowFrom:f.path});lab.appendChild(b);
            }else if(flow&&source===f.path){
              const note=document.createElement('span');note.className='muted';note.textContent=f.path===start?'Start':out.length?'Source':'No links';lab.appendChild(note);
            }
            return;
          }
          if(drawing[f.path]!==undefined){name.className='drawing';const s=document.createElement('i');s.className='spin';lab.appendChild(s);name.textContent=checks[f.path]?.state==='active'?f.name+' · '+checks[f.path].text:drawing[f.path]||f.name;lab.appendChild(name);return}
          const nm=(marks[f.path]||[]).length;name.textContent=f.name+' · '+f.w+'×'+f.h+(links.length&&start===f.path&&!focus?' · '+(window.__startWord||'start'):'')+(nm?' · '+(nm===1?'1 mark':nm+' marks'):'');lab.appendChild(name);
          // design-canvas.md §8: whether the open page fits the width it is shown at.
          const off=stretchable()===f&&views[f.path]?views[f.path].over||0:0;
          if(off>1||wide&&wide.path===f.path){const s=document.createElement('span');s.className=off>1?'off':'muted';s.textContent=off>1?'runs '+off+' px off the edge':'fits';lab.appendChild(s)}
          const c=checks[f.path];if(!c||thumb)return;const dot=document.createElement('span');dot.className='muted';dot.textContent='·';lab.appendChild(dot);
          if(c.state==='issues'){const b=document.createElement('button');b.className='issues';b.textContent=c.text;b.addEventListener('click',e=>{e.stopPropagation();const r=b.getBoundingClientRect();post({issues:f.path,cx:Math.round(r.left),cy:Math.round(r.bottom)})});lab.appendChild(b)}
          else{const s=document.createElement('span');s.className=c.state==='checked'?'ok':'muted';s.textContent=c.text;lab.appendChild(s)}}
        function drawMarks(v){const f=v.f,svg=v.ink;svg.setAttribute('width',f.w);svg.setAttribute('height',heightOf(f));svg.innerHTML='';const cs0=getComputedStyle(document.documentElement),col=cs0.getPropertyValue('--mark').trim()||cs0.getPropertyValue('--accent').trim();
          (marks[f.path]||[]).forEach((m,i)=>{const g=mk('g',{fill:'none',stroke:col,'stroke-width':'4','stroke-linecap':'round','stroke-linejoin':'round'});g.dataset.i=i;const P=m.points;if(!P.length)return;
            if(m.kind==='box'){const a=P[0],b=P[P.length-1];g.appendChild(mk('rect',{x:Math.min(a[0],b[0]),y:Math.min(a[1],b[1]),width:Math.abs(a[0]-b[0]),height:Math.abs(a[1]-b[1]),rx:6}))}
            else{g.appendChild(mk('path',{d:'M'+P.map(p=>p[0]+' '+p[1]).join(' L')}));if(m.kind==='arrow'&&P.length>1){const a=P[P.length-2],b=P[P.length-1],an=Math.atan2(b[1]-a[1],b[0]-a[0]),l=18;g.appendChild(mk('path',{d:'M'+(b[0]-l*Math.cos(an-.5))+' '+(b[1]-l*Math.sin(an-.5))+' L'+b[0]+' '+b[1]+' L'+(b[0]-l*Math.cos(an+.5))+' '+(b[1]-l*Math.sin(an+.5))}))}}
            g.appendChild(mk('path',{d:g.lastChild.getAttribute('d')||'',stroke:'transparent','stroke-width':'16'}));svg.appendChild(g)})}
        function sendMarks(path){post({marks:path,list:(marks[path]||[]).map(m=>({kind:m.kind,points:m.points,around:m.around||null,from:m.from||null,to:m.to||null,els:m.els||null}))})}
        let probeId=0;const probes={};
        function ink(v){const svg=mk('svg',{class:'ink'});v.sheet.appendChild(svg);v.ink=svg;let cur=null;
          const pt=e=>{const r=v.sheet.getBoundingClientRect();return[Math.round((e.clientX-r.left)/z),Math.round((e.clientY-r.top)/z)]};
          svg.addEventListener('pointerdown',e=>{if(mode!=='draw'||focus!==v.f.path)return;e.stopPropagation();e.preventDefault();
            if(tool==='eraser'){const g=e.target.closest('g');if(g){marks[v.f.path].splice(+g.dataset.i,1);drawMarks(v);sendMarks(v.f.path)}return}
            cur={kind:tool,points:[pt(e)]};(marks[v.f.path]=marks[v.f.path]||[]).push(cur);svg.setPointerCapture(e.pointerId)});
          svg.addEventListener('pointermove',e=>{if(!cur)return;const p=pt(e);if(cur.kind==='pen')cur.points.push(p);else cur.points[1]=p;drawMarks(v)});
          svg.addEventListener('pointerup',()=>{if(!cur)return;const m=cur;cur=null;if(m.points.length<2&&m.kind!=='pen'){marks[v.f.path].pop();drawMarks(v);return}
            const id=++probeId;probes[id]={m,path:v.f.path};try{v.fr.contentWindow.postMessage({mason:1,probe:{id,points:m.points}},'*')}catch(e){}sendMarks(v.f.path)})}
        function render(){layout();stage.classList.toggle('board',onBoard);const keep=new Set();frames.forEach((f,i)=>{const p=boxes[f.path];let v=views[f.path];if(!p){if(v){v.el.classList.add('hidden');v.overview=false}return}keep.add(f.path);
          if(!v){const el=document.createElement('div');el.className='frame';const sheet=document.createElement('div');sheet.className='sheet';const fr=document.createElement('iframe');fr.setAttribute('sandbox','allow-scripts allow-same-origin allow-forms');fr.setAttribute('title',f.name);fr.loading='lazy';sheet.appendChild(fr);const more=document.createElement('div');more.className='more';sheet.appendChild(more);const c=document.createElement('div');c.className='catch';c.addEventListener('click',()=>post({focus:f.path}));sheet.appendChild(c);el.appendChild(sheet);const lab=document.createElement('div');lab.className='label';el.appendChild(lab);const warn=document.createElement('div');warn.className='warnline';el.appendChild(warn);world.appendChild(el);el.addEventListener('mouseenter',()=>glide(views[f.path],true));el.addEventListener('mouseleave',()=>glide(views[f.path],false));v=views[f.path]={el,sheet,fr,lab,warn,url:''};ink(v);fr.addEventListener('load',()=>{sendMode(v);sendKnobs(f.path);if(Object.keys(look).length)sendLook(v);measure(v);askFits(v);const p=v.f&&patches[v.f.path];if(p!==undefined&&drawing[v.f.path]!==undefined)try{fr.contentWindow.postMessage({mason:1,patch:p},'*')}catch(e){}})}
          v.el.classList.toggle('overview',overview());v.el.classList.toggle('source',!!edges.length&&f.path===source);v.el.classList.toggle('odd',odd.includes(f.path));
          v.el.style.transformOrigin='0 0';v.el.style.transform='scale('+p.k+')';
          const full=heightOf(f),h=p.h?p.h/p.k:full,card=cardOf(f.path);v.full=full;v.shown=h;
          if(v.overview!==overview()){
            // A page may have loaded in the focused editor, where measurement is disabled.
            if(overview()&&v.overview===false&&v.fr.contentWindow)
              v.fr.contentWindow.postMessage({mason:1,scrollTo:0,measurePage:!heights.has(f.path)},'*');
            const back=overview()&&v.overview===false;v.overview=overview();if(back)measure(v);
          }
          v.el.classList.remove('hidden');v.f=f;v.el.style.left=p.x+'px';v.el.style.top=p.y+'px';v.sheet.style.width=f.w+'px';v.sheet.style.height=h+'px';v.fr.style.width=f.w+'px';v.fr.style.height=(overview()&&!(onBoard&&drawing[f.path]!==undefined)?full:f.h)+'px';v.fr.style.transition='';v.fr.style.transform='';v.el.classList.toggle('long',onBoard&&full>h+8&&drawing[f.path]===undefined);v.el.classList.toggle('untitled',onBoard&&view==='page'&&!!(card&&card.size));v.sheet.querySelector('.catch').title=f.path+' · '+f.w+'×'+f.h;v.lab.style.top=(h+12)+'px';v.warn.style.top=(h+34)+'px';
          const url=src(f,i);if(v.url!==url&&!(v.url&&v.patching)){v.url=url;v.fr.src=url}
          v.el.classList.toggle('drawing',drawing[f.path]!==undefined);v.el.classList.toggle('focused',focus===f.path);v.el.classList.toggle('picking',!!mode&&focus===f.path);v.el.classList.toggle('inking',mode==='draw'&&focus===f.path);v.el.classList.toggle('erasing',tool==='eraser');
          caption(f,v.lab);
          // §0: while the part written shows nothing yet (head and styles only), a centred note instead of a blank sheet.
          if(!v.note){v.note=document.createElement('div');v.note.className='writing';v.sheet.appendChild(v.note)}
          const blank=drawing[f.path]!==undefined&&!(grown[f.path]>0)&&writing[f.path];v.note.textContent=blank?writing[f.path]:'';v.note.style.display=blank?'flex':'none';
          const miss=onBoard?links.filter(l=>l.missing&&l.from===f.path):[];v.warn.textContent=miss.map(l=>'⚠ '+l.warning).join('   ');v.warn.classList.toggle('hidden',!miss.length);
          drawMarks(v);
          if(variantsOf&&f.variantOf===variantsOf&&drawing[f.path]===undefined){const b=document.createElement('button');b.className='primary';b.textContent=keepLabel;b.addEventListener('click',e=>{e.stopPropagation();post({keep:f.path})});v.lab.appendChild(b)}
          for(const old of v.sheet.querySelectorAll('.pin'))old.remove();pins.filter(n=>n.frame===f.path).forEach(n=>{const d=document.createElement('div');d.className='pin';d.textContent=n.n;d.style.left=n.x+'px';d.style.top=n.y+'px';v.sheet.appendChild(d)})});
          for(const k of Object.keys(views))if(!frames.some(f=>f.path===k)){views[k].el.remove();delete views[k]}
          for(const el of world.querySelectorAll('.missing'))el.remove();
          for(const [name,b] of Object.entries(missingBoxes)){const d=document.createElement('div');d.className='missing';Object.assign(d.style,{left:b.x+'px',top:b.y+'px',width:b.w+'px',height:b.h+'px'});const s=document.createElement('span');s.textContent=name.split('/').pop();d.appendChild(s);world.appendChild(d)}
          renderBoard();renderStrip();apply()}
        // §2: the page glides to its end while the pointer rests on its card.
        function glide(v,on){
          if(!v||!onBoard||!v.full||drawing[v.f.path]!==undefined||matchMedia('(prefers-reduced-motion:reduce)').matches)return;
          const extra=v.full-v.shown;if(extra<8)return;const k=boxes[v.f.path]?boxes[v.f.path].k:1;
          v.fr.style.transition=on?'transform '+Math.max(1.2,extra*k/150)+'s linear .25s':'transform .4s cubic-bezier(.2,.8,.2,1)';
          v.fr.style.transform=on?'translateY('+-extra+'px)':'';
        }
        const parts={};
        function part(key,tag,cls,seen){seen.add(key);let e=parts[key];if(!e){e=parts[key]=document.createElement(tag);e.className=cls;world.appendChild(e)}return e}
        function renderBoard(){
          const seen=new Set();
          if(onBoard){
            for(const h of laid.heads){
              const e=part('head|'+h.key,'div','gh',seen),b=document.createElement('b');b.textContent=h.title;e.replaceChildren(b);
              e.style.transform='translate('+h.x+'px,'+h.y+'px)';
              if(h.count){const s=document.createElement('span');s.textContent=h.of>h.count?h.count+' of '+h.of+' '+h.unit+'s':h.count+' '+h.unit+(h.count===1?'':'s');e.appendChild(s)}
              if(h.draw&&!busy){const d=document.createElement('button');d.textContent='Draw the other '+(h.of-h.count);d.onclick=()=>post({drawMissing:h.draw});e.appendChild(d)}
            }
            for(const s of laid.slots){
              const e=part('slot|'+s.page+'|'+s.size,'button','slot',seen);e.textContent=s.w>=56?'Draw '+s.size.toLowerCase():'+';
              e.setAttribute('aria-label','Draw '+s.size.toLowerCase()+' '+s.page);e.disabled=busy;e.onclick=()=>post({drawMissing:s.size,page:s.page});
              Object.assign(e.style,{left:s.x+'px',top:s.y+'px',width:s.w+'px',height:s.h+'px'});
            }
            for(const c of cards){
              if(!c.waiting||frames.some(f=>f.path===c.path)||!laid.boxes[c.path])continue;
              const b=laid.boxes[c.path],e=part('place|'+c.path,'div','place',seen);let s=e.firstChild;if(!s)s=e.appendChild(document.createElement('span'));
              s.textContent=c.title;e.classList.toggle('untitled',view==='page');
              Object.assign(e.style,{left:b.x+'px',top:b.y+'px',width:b.w+'px',height:b.h+'px'});
            }
            if(lastSize!==laid.zoom){lastSize=laid.zoom;post({cardSize:laid.zoom})}
          }
          for(const k of Object.keys(parts))if(!seen.has(k)){parts[k].remove();delete parts[k]}
        }
        const bar=document.getElementById('bar');
        function scrollBoard(y){top=Math.max(0,Math.min(y,Math.max(0,laid.height+looking-stage.clientHeight)));z=1;px=0;py=-top}
        function drawBar(){
          const H=stage.clientHeight,full=onBoard?laid.height+looking:0,on=onBoard&&!thumb&&full>H+1;bar.style.display=on?'block':'none';if(!on)return;
          const h=Math.max(36,H*H/full);bar.style.height=h+'px';bar.style.top=(H-h)*top/(full-H)+'px';
        }
        bar.addEventListener('pointerdown',e=>{e.stopPropagation();e.preventDefault();bar.setPointerCapture(e.pointerId);bar.classList.add('on');const y=e.clientY,t=top,H=stage.clientHeight;
          bar.onpointermove=m=>{moved=true;scrollBoard(t+(m.clientY-y)*(laid.height+looking-H)/Math.max(1,H-bar.offsetHeight));apply()};bar.onpointerup=()=>{bar.onpointermove=null;bar.classList.remove('on')}});
        // Cards jump rather than glide while the size is dragged or the window is resized.
        let stillTimer=0;function still(){stage.classList.add('still');clearTimeout(stillTimer);stillTimer=setTimeout(()=>stage.classList.remove('still'),160)}
        function setSize(n){size=n?Math.round(Math.min(190,Math.max(60,n))):null;if(n)still();render();scrollBoard(top);apply()}
        // §5: the focused frame's versions, newest first, as small live pictures.
        function renderStrip(){const on=!!(history&&focus===history.path&&!thumb);strip.style.display=on?'block':'none';stage.style.bottom='';if(!on){strip.dataset.key='';return}
          const key=history.path+'|'+history.items.map(i=>i.file+(i.name||'')).join(',')+'|'+(history.shown||'');strip.querySelector('.head').textContent=history.head;if(strip.dataset.key===key)return;strip.dataset.key=key;
          const tiles=strip.querySelector('.tiles');tiles.innerHTML='';const f=frames.find(x=>x.path===history.path);if(!f)return;const k=112/f.w;
          for(const it of history.items){const t=document.createElement('div');t.className='tile'+((history.shown||null)===(it.now?null:it.file)?' on':'');const pic=document.createElement('div');pic.className='pic';const fr=document.createElement('iframe');fr.loading='lazy';fr.setAttribute('sandbox','allow-same-origin');fr.style.width=f.w+'px';fr.style.height=f.h+'px';fr.style.transform='scale('+k+')';
            fr.src=f.origin+'/'+f.path.split('/').map(encodeURIComponent).join('/')+(it.now?'?v='+(versions[f.path]||0):'?version='+encodeURIComponent(it.file));pic.appendChild(fr);if(it.now){const b=document.createElement('span');b.className='badge';b.textContent=it.label;pic.appendChild(b)}t.appendChild(pic);
            const n=document.createElement('div');if(it.name){n.className='name';n.textContent=it.name}else n.textContent=it.now?(it.who||''):it.label;t.appendChild(n);
            const r=document.createElement('div');r.className='req';r.textContent=it.name?(it.who||''):(it.request||'');if(r.textContent)t.appendChild(r);t.addEventListener('click',()=>post({version:history.path,file:it.now?null:it.file}));tiles.appendChild(t)}}
        function askFits(v){if(focus===v.f.path&&stretchable())try{v.fr.contentWindow.postMessage({mason:1,fits:1},'*')}catch(e){}}
        function sendMode(v){const m=focus===v.f.path&&mode!=='draw'?mode:'';try{v.fr.contentWindow.postMessage({mason:1,mode:m,props,accent:getComputedStyle(document.documentElement).getPropertyValue('--accent').trim()},'*')}catch(e){}}
        let knobs={};function sendKnobs(path){const k=knobs[path]||{};const v=views[path];if(!v)return;for(const [n,val] of Object.entries(k))try{v.fr.contentWindow.postMessage({mason:1,knob:n,value:val},'*')}catch(e){}}
        function toAll(m){for(const v of Object.values(views))try{v.fr.contentWindow.postMessage(Object.assign({mason:1},m),'*')}catch(e){}}
        window.addEventListener('message',ev=>{const d=ev.data||{};if(!d.mason)return;
          if(play&&play.fr&&play.fr.contentWindow===ev.source){if(d.nav)playNav(d.nav);if(d.esc){play.trail=[];leavePlay(false)}return}
          if(d.esc){post({esc:1});return}
          const v=Object.values(views).find(x=>x.fr.contentWindow===ev.source);if(!v)return;
          if(d.parts){if(overview())post({parts:v.f.path,...d.parts});return}
          if(typeof d.over==='number'){if(focus===v.f.path){v.over=d.over;caption(v.f,v.lab);post({over:d.over,wide:v.f.w,stretched:!!wide})}return}
          if(typeof d.scroll==='number'){scrolls[v.f.path]=d.scroll;return}
          if(Number.isFinite(d.pageHeight)&&d.pageHeight>0&&overview()&&boxes[v.f.path]&&v.f.kind!=='svg'&&!slide(v.f)){
            const h=Math.min(60000,Math.ceil(d.pageHeight));
            if(heights.get(v.f.path)!==h){
              heights.set(v.f.path,h);
              if(!pendingLayout)pendingLayout=requestAnimationFrame(()=>{pendingLayout=0;render();if(!moved&&overview()&&!onBoard)fit()});
            }
            return;
          }
          if(typeof d.grow==='number'){if(drawing[v.f.path]!==undefined&&grown[v.f.path]!==d.grow){grown[v.f.path]=d.grow;render();if(thumb)fit();else follow()}return}
          if(d.probe){const p=probes[d.probe];delete probes[d.probe];if(p){const key=JSON.stringify(p.m.points[0])+p.m.kind;const m=(marks[p.path]||[]).find(x=>JSON.stringify(x.points[0])+x.kind===key)||p.m;m.around=d.around;m.from=d.from;m.to=d.to;m.els=d.els||null;sendMarks(p.path)}return}
          if(d.select){const fb=v.fr.getBoundingClientRect();post({select:v.f.path,refresh:!!d.refresh,items:d.items.map(i=>Object.assign(i,{cx:Math.round(fb.left+i.cx*z),cy:Math.round(fb.top+i.cy*z)}))});return}
          if(d.nav||d.cx===undefined)return;
          const fb=v.fr.getBoundingClientRect(),cx=Math.round(fb.left+d.cx*z),cy=Math.round(fb.top+d.cy*z);
          if(d.pick)post({pick:v.f.path,selector:d.selector,text:d.text,description:d.description,x:d.x,y:d.y,cx,cy});
          if(d.edit)post({edit:v.f.path,old:d.old,now:d.now,selector:d.selector,description:d.description,x:d.x,y:d.y,cx,cy})});
        window.chrome&&window.chrome.webview&&window.chrome.webview.addEventListener('message',ev=>{const m=ev.data||{};
          if(m.theme){for(const [k,v] of Object.entries(m.theme))document.documentElement.style.setProperty(k,v);if(m.keep)keepLabel=m.keep}
          if('flow' in m){flow=m.flow;source=m.source||null;view=m.view||view;if(!m.frames){render();fit()}}
          // Another project's pages can have the same names: none of the last one's stay loaded.
          if(m.project){for(const p of new Set([...Object.keys(views),...Object.keys(versions)]))versions[p]=(versions[p]||0)+1;heights.clear();scrolls={}}
          if('look' in m){look=m.look||{};before=false;if(!m.kept)showLook(m.wave)}
          if('before' in m){before=m.before;showLook(false)}
          if('looking' in m&&looking!==m.looking){looking=m.looking;render();if(!onBoard&&!moved)fit()}
          if('odd' in m){odd=m.odd||[];render();const first=odd.map(p=>boxes[p]).find(Boolean);if(onBoard&&first&&!odd.some(p=>boxes[p]&&boxes[p].y>=top&&boxes[p].y+40<top+stage.clientHeight)){scrollBoard(first.y-60);apply()}}
          if(m.gripWord)gripWord=m.gripWord;
          if(m.stretch){stretch(m.stretch);render();fit()}
          if('focus' in m&&m.focus!==focus||'focusOnly' in m&&m.focusOnly!==focus||m.mode||m.history)unstretch();
          if(m.frames){
            const before=frames.length,held=wide;unstretch();
            for(const old of frames)
              if(!m.frames.some(f=>f.path===old.path&&f.origin===old.origin&&f.w===old.w))heights.delete(old.path);
            frames=m.frames;cards=m.cards||[];busy=!!m.busy;
            if('focus' in m)focus=m.focus;
            if('variantsOf' in m)variantsOf=m.variantsOf;
            if(held&&held.path===focus){const f=frames.find(f=>f.path===focus);if(f){f.own=f.w;f.w=held.w;wide=held}}
            render();if(focus&&views[focus])askFits(views[focus]);
            if(!fitted||m.fit||before===0||thumb||(overview()&&!moved&&!onBoard)){fitted=frames.length>0;fit()}
          }
          if('cardSize' in m)setSize(m.cardSize);
          if('focusOnly' in m){focus=m.focusOnly;variantsOf=m.variantsOf||null;render();fit();if(focus&&views[focus])askFits(views[focus])}
          if(m.drawing){writing=m.writing||{};const was=drawing;drawing=m.drawing;const fresh=Object.keys(drawing).find(p=>was[p]===undefined);if(fresh){following=fresh;moved=false;delete grown[fresh]}for(const p of Object.keys(grown))if(drawing[p]===undefined)delete grown[p];if(!Object.keys(drawing).length)following=null;render();follow()}
          if(m.checks){checks=m.checks;render()}
          if(m.links){links=m.links;start=m.start||null;if(m.startWord)window.__startWord=m.startWord;render();if(overview()&&!moved&&!onBoard)fit()}
          if(m.props)props=m.props;
          if(m.adjust){const v=views[m.adjust];if(v)try{v.fr.contentWindow.postMessage({mason:1,adjust:m.list,show:m.show!==false},'*')}catch(e){}}
          if(m.unpick)for(const v of Object.values(views))try{v.fr.contentWindow.postMessage({mason:1,unpick:1},'*')}catch(e){}
          if(m.pickTag){const v=views[m.pickTag.frame];if(v)try{v.fr.contentWindow.postMessage({mason:1,pickTag:m.pickTag},'*')}catch(e){}}
          if(m.marks){marks[m.marks]=(m.list||[]).map(x=>({kind:x.kind,points:x.points,around:x.around,from:x.from,to:x.to}));render()}
          if(m.clearMarks){marks={};render()}
          if(m.tool){tool=m.tool;render()}
          if('history' in m){history=m.history;const was=shownVersion[history?history.path:''];if(history)shownVersion[history.path]=history.shown||null;else shownVersion={};render()}
          if('play' in m){if(m.play)enterPlay(m.play);else leavePlay(true)}
          if(m.reload){for(const p of m.reload){heights.delete(p);versions[p]=(versions[p]||0)+1;const v=views[p];if(v)v.patching=false}if(strip.dataset)strip.dataset.key='';render()}
          if(m.patch){patches[m.patch]=m.html;const v=views[m.patch];if(v){v.patching=true;try{v.fr.contentWindow.postMessage({mason:1,patch:m.html},'*')}catch(e){}}}
          if('mode' in m){mode=m.mode;for(const v of Object.values(views))sendMode(v);render()}
          if(m.pins){pins=m.pins;render()}
          if(m.knob){(knobs[m.path]=knobs[m.path]||{})[m.knob]=m.value;if(m.all)for(const v of Object.values(views)){(knobs[v.f.path]=knobs[v.f.path]||{})[m.knob]=m.value}if(m.all)toAll({knob:m.knob,value:m.value});else sendKnobs(m.path)}
          if(m.reset){if(m.path){delete knobs[m.path];const v=views[m.path];if(v)try{v.fr.contentWindow.postMessage({mason:1,reset:1},'*')}catch(e){}}else{knobs={};toAll({reset:1})}}
          if(onBoard&&m.zoom){setSize(m.zoom==='in'?laid.zoom*1.15:m.zoom==='out'?laid.zoom*.87:null);if(m.zoom==='fit')fit();return}if(m.zoom&&m.zoom!=='fit')moved=true;if(m.zoom==='fit')fit();else if(m.zoom==='100')actual();else if(m.zoom==='in'||m.zoom==='out'){const W=stage.clientWidth/2,H=stage.clientHeight/2,k=m.zoom==='in'?1.25:.8;px=W-(W-px)*k;py=H-(H-py)*k;z*=k;apply()}});
        stage.addEventListener('wheel',e=>{e.preventDefault();if(thumb)return;moved=true;if(onBoard){if(e.ctrlKey)setSize(laid.zoom*Math.exp(-e.deltaY*.001));else{scrollBoard(top+e.deltaY);apply()}return}if(e.ctrlKey){const r=stage.getBoundingClientRect(),cx=e.clientX-r.left,cy=e.clientY-r.top,k=Math.exp(-e.deltaY*.0015),nz=Math.min(4,Math.max(.02,z*k));px=cx-(cx-px)*nz/z;py=cy-(cy-py)*nz/z;z=nz}else{px-=e.shiftKey?e.deltaY:e.deltaX;py-=e.shiftKey?0:e.deltaY}apply()},{passive:false});
        let drag=null;stage.addEventListener('pointerdown',e=>{if(thumb||(e.target!==stage&&e.target!==world&&e.target!==over&&e.button!==1))return;moved=true;drag={x:e.clientX,y:e.clientY,px,py};stage.classList.add('panning');stage.setPointerCapture(e.pointerId)});
        stage.addEventListener('pointermove',e=>{if(!drag)return;px=drag.px+e.clientX-drag.x;py=drag.py+e.clientY-drag.y;if(onBoard)top=-py;apply()});
        stage.addEventListener('pointerup',()=>{drag=null;stage.classList.remove('panning')});
        // §8 Play: the start frame full size; its links move between frames; Back and Esc leave; dots show where you are.
        function enterPlay(p){leavePlay(true);const f=frames.find(x=>x.path===p.start);if(!f)return;play=Object.assign({},p,{trail:[],f,back:false});document.getElementById('stage').style.display='none';playEl.style.display='flex';
          playEl.querySelector('.back').textContent=p.back;playEl.querySelector('.esc').textContent=p.esc;playEl.querySelector('.hint').textContent=p.hint;
          const body=playEl.querySelector('.body');body.innerHTML='';const sheet=document.createElement('div');sheet.className='sheet';const fr=document.createElement('iframe');fr.setAttribute('sandbox','allow-scripts allow-same-origin allow-forms');fr.style.width=f.w+'px';fr.style.height=f.h+'px';sheet.style.width=f.w+'px';sheet.style.height=f.h+'px';sheet.appendChild(fr);body.appendChild(sheet);play.fr=fr;play.sheet=sheet;
          fr.src=f.origin+'/'+f.path.split('/').map(encodeURIComponent).join('/');sizePlay();playEl.focus()}
        function sizePlay(){if(!play)return;const body=playEl.querySelector('.body'),W=body.clientWidth,H=body.clientHeight,f=play.f,k=Math.min(1,(W-32)/f.w,(H-24)/f.h);Object.assign(play.sheet.style,{transform:'scale('+k+')',transformOrigin:'0 0',left:((W-f.w*k)/2)+'px',top:'12px'})}
        function playNav(path){if(!play)return;if(play.back)play.back=false;else if(play.trail[play.trail.length-1]!==path)play.trail.push(path);const name=p=>p.split('/').pop().replace(/\.(html?|svg)$/i,'');
          playEl.querySelector('.title').textContent=play.title+path.split('/').pop();playEl.querySelector('.trail').textContent=play.trail.map(name).join(' → ');
          const dots=playEl.querySelector('.dots');dots.innerHTML='';for(const f of frames.filter(f=>!f.variantOf&&f.kind!=='svg')){const i=document.createElement('i');if(f.path===path)i.className='on';i.title=f.name;dots.appendChild(i)}post({played:path,trail:play.trail})}
        function leavePlay(quiet){if(!play){return}if(!quiet&&play.trail.length>1){play.trail.pop();play.back=true;const to=play.trail[play.trail.length-1];play.fr.src=play.f.origin+'/'+to.split('/').map(encodeURIComponent).join('/');return}
          play=null;playEl.style.display='none';document.getElementById('stage').style.display='';playEl.querySelector('.body').innerHTML='';if(!quiet)post({play:null});render()}
        playEl.querySelector('.back').addEventListener('click',()=>leavePlay(false));
        addEventListener('resize',sizePlay);
        addEventListener('keydown',e=>{if(play){if(e.key==='Escape'){play.trail=[];leavePlay(false)}return}
          if(looking&&!mode&&(e.key===' '||e.key==='Escape')){post(e.key===' '?{shuffle:1}:{closeLook:1});e.preventDefault();return}
          if(focus&&!mode&&!e.ctrlKey&&(e.key==='ArrowLeft'||e.key==='ArrowRight')){const all=groupOf(focus),to=all[all.findIndex(c=>c.path===focus)+(e.key==='ArrowLeft'?-1:1)];if(to&&to.path!==focus)post({focus:to.path});e.preventDefault();return}
          if(!e.ctrlKey&&!e.altKey&&(e.key==='s'||e.key==='S'||e.key==='d'||e.key==='D')&&focus){post({tool:e.key.toLowerCase()==='s'?'select':'draw'});e.preventDefault();return}
          if(onBoard){const H=stage.clientHeight,by={ArrowDown:60,ArrowUp:-60,PageDown:H*.9,PageUp:-H*.9,Home:-1e9,End:1e9}[e.key];if(by){scrollBoard(top+by);apply();e.preventDefault();return}
            const n=e.key==='f'||e.key==='F'?null:!e.ctrlKey?0:e.key==='='||e.key==='+'?laid.zoom*1.15:e.key==='-'?laid.zoom*.87:e.key==='0'?null:0;if(n!==0){setSize(n);if(n===null)fit();e.preventDefault()}return}
          if(e.key==='f'||e.key==='F'){fit();e.preventDefault()}if(e.key==='Escape'&&focus)post({focus:null});if(e.ctrlKey&&(e.key==='0'))actual();if(e.ctrlKey&&(e.key==='='||e.key==='+')){moved=true;z*=1.25;apply()}if(e.ctrlKey&&e.key==='-'){moved=true;z*=.8;apply()}});
        addEventListener('resize',()=>{if(fitted&&!play){if(onBoard)still();render();if(!onBoard)fit()}});

        // Pages below the window load once those in it have, so every page of a group is measured.
        if(!thumb)setInterval(()=>{const v=Object.values(views).find(v=>v.fr.loading==='lazy'&&overview());if(v)v.fr.loading='eager'},150);
        post({ready:1})})();
        </script></body></html>
        """;
}
