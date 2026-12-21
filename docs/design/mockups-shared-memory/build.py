# Draws the shared-memory boards for the Models page. Run from the repository root.
import pathlib
A = "../../../windows/src/MasonAgent/Assets/"
def line(t, s): return f'<div class="ln"><i class="{t}">{dict(g="✓", w="▲", n="○")[t]}</i>{s}</div>'
def bar(parts): return '<div class="bar">' + "".join(f'<b class="{c}" style="width:{w}%"></b>' for c, w in parts) + "</div>"
def chips(cs): return '<div class="chips">' + "".join(f'<div class="chip {"on" if on else ""}"><b>{a}</b><span class="{t}">{b}</span></div>' for a, b, t, on in cs) + "</div>"
def opt(on, a, b): return f'<div class="opt {"on" if on else ""}"><i></i><div><b>{a}</b><span>{b}</span></div></div>'
def card(quant, can, label, lt, head, lines, parts, note, cs, extra="", top="", name="NemoChonk-Nano-95B-A7B-Preview", btn="Load model", ghost=False, sizes="All 5 sizes"):
    return f'''<h1>Models</h1><section class="card"><img class="bear" src="{A}Poses/choose-model.png"><div class="mut s">Not loaded</div><div class="name">{name} <em>⌄</em></div><div class="mono">{quant}</div><div class="can">{can}</div>{top}
<div class="lab {lt}">{label}</div><div class="head">{head}</div><div class="row"><div>{"".join(line(*l) for l in lines)}</div><button class="{"ghost" if ghost else ""}">{btn}</button></div>{bar(parts)}<div class="mut s">{note}</div>
<div class="row o"><b>Other sizes</b><span class="mut s">Coding sessions need 16K or more</span></div>{chips(cs)}<div class="links"><a>{sizes}</a><a>Custom size</a></div>{extra}<div class="mut s last">Mason places the model for you and remembers your choice for {name}.</div></section>'''
CAN = '<span><i class="w">✕</i> Doesn’t say it calls tools</span><span><i class="g">✓</i> Reads images</span>'
B = {}
B["1-shared-fits"] = ("Vulkan", card("Q8_K_XL · 54.0 GB", CAN, "Best fit for this computer", "", "32K context",
  [("g", "Enough for coding sessions"), ("g", "All on your Radeon 8065S, full speed"), ("g", "61.9 of 160.0 GB shared memory")],
  [("oth", 6), ("mod", 34), ("ctx", 4.7)], "Your Radeon 8065S shares this computer’s memory. Other apps are using 9.6 GB of it.",
  [("4K", "Short chats only", "mut", 0), ("8K", "Short chats only", "mut", 0), ("16K", "Fits", "mut", 0), ("32K", "Best fit", "g", 1)]))
B["2-shared-too-big"] = ("Vulkan", card("Q6_K · 148.2 GB", CAN.replace("w\">✕</i> Doesn’t say it calls", "g\">✓</i> Calls"), "Your choice", "", "128K context",
  [("g", "Enough for coding sessions"), ("w", "14.3 GB runs on the processor, slower replies"), ("w", "164.7 GB of shared memory in all")],
  [("oth", 5), ("mod", 82), ("ctx", 13)], "Your Radeon 8065S can use up to 160.0 GB of this computer’s memory.",
  [("32K", "Fits", "mut", 0), ("64K", "Best fit", "g", 0), ("128K", "Slower: 14.3 GB too big", "w", 1), ("256K", "Too big for this computer", "r", 0)],
  '<div class="q">128K is 14.3 GB too big for your Radeon 8065S. How should it fit?</div>' + opt(1, "Run 14.3 GB on the processor", "Full accuracy. Replies are slower.") + opt(0, "Pack the conversation tighter", "Stays on the graphics chip at full speed. Very long sessions can lose a little accuracy."), name="Example-Large-230B", sizes="All 8 sizes"))
B["3-engine-cannot-use-graphics"] = ("CPU", card("Q8_K_XL · 54.0 GB", CAN, "Largest that fits in memory", "", "32K context",
  [("g", "Enough for coding sessions"), ("w", "Runs on the processor, slowest"), ("g", "61.9 of 182.4 GB system memory")],
  [("oth", 5), ("mod", 30), ("ctx", 4)], "Other apps are using 9.6 GB of system memory.",
  [("4K", "Short chats only", "mut", 0), ("8K", "Short chats only", "mut", 0), ("16K", "Fits, slowest", "w", 0), ("32K", "Largest that fits", "w", 1)],
  top='<div class="notice"><i class="w">▲</i><div><b>Your engine can’t use your Radeon 8065S</b><span>The Vulkan engine can, and this model would run at full speed.</span></div><button>Get the Vulkan engine</button></div>', ghost=True))
B["4-too-big"] = ("Vulkan", card("Q8_0 · 243.0 GB", CAN, "Too big for this computer", "r", "Needs 247.1 GB",
  [("w", "This computer has 172.8 GB free for a model"), ("w", "It is likely to fail or stop responding if you load it")],
  [("oth", 5), ("mod", 95)], "Your Radeon 8065S shares this computer’s memory. Other apps are using 9.6 GB of it.",
  [("16K", "Too big for this computer", "r", 1), ("32K", "Too big for this computer", "r", 0), ("64K", "Too big for this computer", "r", 0), ("128K", "Too big for this computer", "r", 0)],
  name="Example-Huge-240B", btn="Load anyway", ghost=True, sizes="All 7 sizes"))
CSS = '''@font-face{font-family:Manrope;src:url(%sFonts/Manrope.ttf)}*{box-sizing:border-box}body{margin:0;width:1440px;background:#151a2f;color:#f1f2fb;font:14px "Segoe UI Variable Text","Segoe UI",sans-serif;display:grid;grid-template:40px auto/250px 1fr}
header{grid-column:1/3;border-bottom:1px solid #2b3353;display:flex;align-items:center;padding:0 14px;font-weight:600}header span{margin-left:auto;margin-right:260px;background:#222a45;border:1px solid #323b5e;border-radius:7px;padding:5px 12px;font-weight:400;font-size:13px;color:#c4c8dd}
nav{border-right:1px solid #2b3353;background:#101426;padding:10px 8px}nav div{padding:8px 12px;border-radius:7px;margin-bottom:3px}nav .on{background:#1f2640}nav .new{background:#1d2338;font-weight:600}
main{padding:24px 0 30px;width:880px;margin:0 auto}h1{font:700 21px Manrope;margin:0 0 18px}.card{position:relative;background:#222b47;border:1px solid #323b5e;border-radius:12px;padding:24px}
.bear{position:absolute;right:24px;top:22px;width:122px}.s{font-size:12.5px}.mut{color:#a9aec8}.name{font:700 24px Manrope;background:#2c3553;border-radius:7px;display:inline-block;padding:4px 12px;margin:6px 0 5px -10px}.name em{font-style:normal;font-size:16px;color:#c4c8dd}
.mono{font:12.5px Consolas;color:#b9bed6}.can{display:flex;gap:18px;margin:10px 0 16px;color:#c4c8dd}i{font-style:normal}.g{color:#7fdca4}.w{color:#f4c15d}.r{color:#ff9a9a}.n{color:#a9aec8}
.lab{color:#b4b5ff;font-weight:600;font-size:12.5px;margin-top:16px}.lab.r{color:#ff9a9a}.head{font:700 36px Manrope;margin:8px 0 14px}.row{display:flex;justify-content:space-between;align-items:flex-end}.ln{margin:6px 0}.ln i{display:inline-block;width:24px;font-size:13px}
button{width:200px;height:34px;border:0;border-radius:6px;background:#b4b5ff;color:#171a30;font:600 13.5px "Segoe UI"}button.ghost{background:#323b5e;color:#f1f2fb}.bar{display:flex;height:10px;border-radius:5px;overflow:hidden;background:#2c3453;margin:18px 0 9px}.bar b{height:10px}.oth{background:#777b8c}.mod{background:#b4b5ff}.ctx{background:#777db8}
.o{margin:20px 0 9px}.chips{display:grid;grid-template-columns:repeat(4,1fr);gap:10px}.chip{border:1px solid #323b5e;border-radius:8px;padding:10px 12px}.chip b,.chip span{display:block}.chip span{font-size:12.5px;margin-top:2px}.chip.on,.opt.on{border-color:#b4b5ff;background:#323a5b}.links{display:flex;gap:20px;margin:11px 0 0}.links a{color:#b4b5ff;font-size:13px}
.q{font-weight:600;margin:20px 0 9px}.opt{display:flex;gap:14px;border:1px solid #323b5e;border-radius:8px;padding:11px 13px;margin-bottom:8px}.opt i{width:16px;height:16px;border-radius:50%%;border:2px solid #8f95b4;margin-top:2px}.opt.on i{border-color:#b4b5ff;box-shadow:inset 0 0 0 3px #323a5b;background:#b4b5ff}.opt span,.notice span{display:block;color:#b9bed6;font-size:12.5px;margin-top:2px}.last{margin-top:20px}
.notice{display:flex;gap:12px;align-items:center;border:1px solid #6b5a34;background:#2f2f42;border-radius:8px;padding:12px 14px}.notice div{flex:1}.two{display:grid;grid-template-columns:1fr 1fr;gap:16px;margin-top:16px}.two div{border:1px solid #323b5e;border-radius:10px;padding:13px 18px}.two span{display:block;color:#a9aec8;font-size:12.5px;margin-top:3px}''' % A
here = pathlib.Path(__file__).parent
for k, (engine, body) in B.items():
    (here / (k + ".html")).write_text(f'<!doctype html><meta charset="utf-8"><title>{k}</title><style>{CSS}</style><header>Mason Agent<span>● No model running ⌄</span></header><nav><div class="new">＋ New session</div><div>Search</div><div class="on">Models</div></nav><main>{body}<div class="two"><div><b>Files and folders</b><span>3 models · 445.2 GB in 1 folder</span></div><div><b>Engine</b><span>llama.cpp b13034 · {engine} · up to date</span></div></div></main>', "utf-8")
