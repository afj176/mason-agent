'use strict';
const ts = require('./typescript/typescript.js');
const fs = require('node:fs');
const path = require('node:path');
const req = JSON.parse(fs.readFileSync(0, 'utf8'));
const root = '/mason-project/';
const map = new Map(Object.entries(req.files).map(([k,v])=>[root+k.replaceAll('\\','/'),v]));
const lib = path.join(__dirname,'typescript');
// TypeScript asks for its own library with '/' separators even on Windows, so compare resolved folders, not spellings.
// Without this no standard library loads there and every browser script reports 'document' and 'Float32Array' as unknown.
const same = (a,b)=>process.platform==='win32'?a.toLowerCase()===b.toLowerCase():a===b;
const isLib = n=>same(path.resolve(path.dirname(n)),path.resolve(lib)) && /^lib[.\w-]*\.d\.ts$/i.test(path.basename(n));
function read(name) {
  if (map.has(name)) return map.get(name);
  if (isLib(name)) return fs.readFileSync(name,'utf8');
}
// Plain JavaScript is not type-checked unless it asks to be (a `// @ts-check` comment), as in editors. Type complaints such as
// "getContext does not exist on HTMLElement" are not runtime errors, and models answer them with TypeScript casts that break a .js file.
// Syntax errors and TypeScript-only syntax in a .js file are still reported.
const options={allowJs:true,checkJs:false,noEmit:true,allowNonTsExtensions:true,target:ts.ScriptTarget.ESNext,
  module:ts.ModuleKind.ESNext,moduleResolution:ts.ModuleResolutionKind.Bundler,jsx:ts.JsxEmit.Preserve};
const host={getScriptFileNames:()=>[...map.keys()],getScriptVersion:()=> '1',getCurrentDirectory:()=>root,
  getCompilationSettings:()=>options,getDefaultLibFileName:()=>path.join(lib,ts.getDefaultLibFileName(options)),
  fileExists:n=>map.has(n)||(isLib(n)&&fs.existsSync(n)),
  readFile:read,getScriptSnapshot:n=>{const source=read(n);return source===undefined?undefined:ts.ScriptSnapshot.fromString(source);}};
const service=ts.createLanguageService(host);
const file=root+req.path.replaceAll('\\','/');
const program=service.getProgram();
const source=program.getSourceFile(file);
function location(n,pos){const item=program.getSourceFile(n);const at=item.getLineAndCharacterOfPosition(pos);return {file:n.slice(root.length),line:at.line+1,column:at.character+1};}
let results;
if(req.mode==='diagnostics'){
  results=[...service.getSyntacticDiagnostics(file),...service.getSemanticDiagnostics(file)]
    .filter(d=>d.file && map.has(d.file.fileName)).slice(0,150).map(d=>({...location(d.file.fileName,d.start??0),code:d.code,message:ts.flattenDiagnosticMessageText(d.messageText,' ')}));
}else{
  const pos=source.getPositionOfLineAndCharacter(req.line-1,req.column-1);
  const hits=req.mode==='definitions'?service.getDefinitionAtPosition(file,pos):service.getReferencesAtPosition(file,pos);
  results=(hits||[]).filter(h=>map.has(h.fileName)).slice(0,150).map(h=>location(h.fileName,h.textSpan.start));
}
console.log(JSON.stringify({engine:'TypeScript '+ts.version,partial:req.partial,results}));
