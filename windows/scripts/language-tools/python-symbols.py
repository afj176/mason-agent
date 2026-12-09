import json
import pathlib
import shutil
import sys
import tempfile

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent / "python"))
import jedi

# The host writes UTF-8 whatever the console's code page.
sys.stdin.reconfigure(encoding="utf-8")


def apply(request, root):
    """Writes the files a request carries (all of them, or only the changed ones for a long-lived helper) and removes the gone ones."""
    for name in request.get("removed") or []:
        dest = (root / name).resolve()
        if dest.is_relative_to(root) and dest.is_file():
            dest.unlink()
    for name, source in (request.get("files") or {}).items():
        dest = (root / name).resolve()
        if not dest.is_relative_to(root):
            raise ValueError("Invalid snapshot path")
        dest.parent.mkdir(exist_ok=True, parents=True)
        dest.write_text(source, encoding="utf-8")


def answer(request, root, project):
    main = root / request["path"]
    script = jedi.Script(code=main.read_text(encoding="utf-8"), path=main, project=project)
    results = []
    if request["mode"] == "diagnostics":
        for error in script.get_syntax_errors():
            results.append(dict(file=request["path"], line=error.line, column=error.column+1, message=error.get_message()))
    else:
        pos = (request["line"], request["column"]-1)
        hits = script.goto(*pos, follow_imports=True) if request["mode"] == "definitions" else script.get_references(*pos, scope="project")
        for hit in hits:
            if hit.module_path and hit.module_path.is_relative_to(root):
                results.append(dict(file=hit.module_path.relative_to(root).as_posix(),line=hit.line,column=hit.column+1))
    return dict(engine="Jedi "+jedi.__version__,partial=request.get("partial", False),results=results[:150])


def open_project(root):
    jedi.settings.cache_directory = str(root / ".jedi-cache")
    return jedi.Project(root, sys_path=[str(root)], smart_sys_path=False, load_unsafe_extensions=False)


if "--serve" in sys.argv:
    # One JSON request per line on standard input, one JSON answer per line back, until standard input closes. The copy
    # of the project stays between requests, so each request carries only what changed (harness-speed §9).
    folder = tempfile.mkdtemp(prefix="mason-symbols-")
    try:
        root = pathlib.Path(folder).resolve()
        project = open_project(root)
        for line in sys.stdin:
            if not line.strip():
                continue
            request = None
            try:
                request = json.loads(line)
                if request.get("reset"):
                    for child in root.iterdir():
                        if child.name != ".jedi-cache":
                            shutil.rmtree(child) if child.is_dir() else child.unlink()
                apply(request, root)
                out = dict(id=request.get("id"), **answer(request, root, project))
            except Exception as error:
                out = dict(id=request.get("id") if isinstance(request, dict) else None, error=str(error))
            sys.stdout.write(json.dumps(out) + "\n")
            sys.stdout.flush()
    finally:
        shutil.rmtree(folder, ignore_errors=True)
else:
    request = json.load(sys.stdin)
    with tempfile.TemporaryDirectory(prefix="mason-symbols-") as folder:
        root = pathlib.Path(folder).resolve()
        apply(request, root)
        print(json.dumps(answer(request, root, open_project(root))))
