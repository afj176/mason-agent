using Microsoft.Playwright;
using System.Text.Json;

namespace Mason.Code;

public sealed record ComputerAction(string Op, int Control, string Value);
public sealed record ComputerObservation(string Text,string Accessibility,string[] Selectors)
{
    public string[] ProductSections {get;init;}=[];
    public string[] ElementIds {get;init;}=[];
}
public interface ICodeBrowserOperator
{
    Task<ComputerAction> ChooseAction(string task,ComputerObservation observation,IReadOnlyList<string> history,CancellationToken ct);
    Task<BrowserScenario[]> DesignReview(string request,string path,ComputerObservation observation,CancellationToken ct);
}

public static class CodeComputerUse
{
    // The DOM is observed inside the same disposable Edge context used for acceptance.
    // Element handles bind actions to the observed node, even when page scripts reorder controls.
    const string Controls="button:visible, a[href]:visible, input:not([type=password]):not([type=hidden]):not([type=file]):visible, select:visible, textarea:visible, [role=button]:visible";
    static async Task<(ComputerObservation Observation,IElementHandle[] Handles)> Observe(IPage page)
    {
        var handles=(await page.Locator(Controls).ElementHandlesAsync()).Take(64).ToArray();
        var selectors=new List<string>();
        var sections=new List<string>();
        foreach(var element in handles){
            sections.Add(await element.EvaluateAsync<string>("""
                el => {for(let n=el.parentElement;n && n!==document.body;n=n.parentElement){
                    const title=n.querySelector('h2,h3,[role=heading]');
                    if(title && n.querySelectorAll('button,[role=button]').length===1){
                        const container=n.id?'#'+CSS.escape(n.id):':is(section,article,div):has(> :text-is('+JSON.stringify(title.innerText.trim())+'))';
                        return title.innerText.trim()+' | '+container;
                    }
                }return '';}
                """));
            selectors.Add(await element.EvaluateAsync<string>("""
                el => {
                  let path = [], node = el;
                  while (node && node !== document.documentElement) {
                    if (node.id && document.querySelectorAll('#'+CSS.escape(node.id)).length === 1) {
                      path.unshift('#'+CSS.escape(node.id)); break;
                    }
                    let index = 1;
                    for(let prev=node.previousElementSibling;prev;prev=prev.previousElementSibling) if(prev.tagName===node.tagName) index++;
                    path.unshift(node.localName + ':nth-of-type('+index+')'); node=node.parentElement;
                  }
                  return path.join(' > ') + ' | ' + (el.getAttribute('aria-label') || el.innerText || el.name || el.type || '').slice(0,120);
                }
                """));
        }
        var body=page.Locator("body");
        static string Clip(string s,int n)=>s.Length<=n?s:s[..n];
        // Include rendered IDs for noninteractive outputs; a reviewer needs a stable assertion target.
        var outputs=await page.Locator("[id]:visible").EvaluateAllAsync<string>("els=>els.slice(0,100).map(e=>'#'+CSS.escape(e.id)+' | '+e.tagName.toLowerCase()).join('\\n')");
        var ids=await page.Locator("[id]").EvaluateAllAsync<string[]>("els=>els.slice(0,150).map(e=>'#'+CSS.escape(e.id))");
        return(new ComputerObservation(Clip(await body.InnerTextAsync(),4500),Clip(await body.AriaSnapshotAsync(),5000)+"\nVisible elements\n"+Clip(outputs,2500),[..selectors]){ProductSections=[..sections],ElementIds=ids},handles);
    }

    public static Task<string> Run(CodeWorkspace workspace,string path,string task,ICodeBrowserOperator model,string artifacts,CancellationToken ct,CodePreviewServer? live=null)
    {
        if(string.IsNullOrWhiteSpace(task)||task.Length>2400)throw new ArgumentException("Provide a bounded browser task.");
        var trace=new List<string>();
        return CodeBrowserVerification.Interact(workspace,path,async(page,token)=>{
            Directory.CreateDirectory(artifacts);
            var explicitOutcome=System.Text.RegularExpressions.Regex.Match(task,@"(?i)\b(?:after observing|until you see|after you see)\s+(.+?)[.!]?\s*$");
            string? previousState=null;ComputerAction? previousAction=null;
            for(int i=0;i<16;i++){
                token.ThrowIfCancellationRequested();
                var (observation,handles)=await Observe(page);
                try{
                    string currentState=JsonSerializer.Serialize(observation);
                    string target=explicitOutcome.Success?explicitOutcome.Groups[1].Value.Trim().Trim('"','\''):"";
                    bool reached=i>0 && target.Length>0 && await page.GetByText(target,new(){Exact=true}).Filter(new(){Visible=true}).CountAsync()>0;
                    var next=reached?new ComputerAction("finish",0,"Observed "+target):await model.ChooseAction(task,observation,trace,token);
                    await File.AppendAllTextAsync(Path.Combine(artifacts,"actions.jsonl"),JsonSerializer.Serialize(new{step=i+1,observation,action=next})+"\n",token);
                    if(next==previousAction && previousState==currentState)throw new InvalidDataException("Repeated browser action produced no visible change. See the action trace.");
                    previousState=currentState;previousAction=next;
                    if(next.Op=="finish"){
                        if(target.Length>0&&!reached)throw new InvalidDataException("Requested browser outcome was not observed: "+target);
                        var screenshot=Path.Combine(artifacts,"final.png");
                        await page.ScreenshotAsync(new(){Path=screenshot,Timeout=5000});
                        // The answer is the model's word; the final page is Mason's evidence. A model that reads images looks at
                        // the picture and says whether it supports the answer (as macOS and Linux check a browse answer).
                        object? answerCheck=null;
                        if(model is ICodeVisualJudge looker && await looker.VisualJudge(token) is {} judgeName)
                        {
                            try{
                                var jpeg=await page.ScreenshotAsync(new(){Type=Microsoft.Playwright.ScreenshotType.Jpeg,Quality=70,Timeout=5000});
                                var frame=new DesktopFrame(1280,850,CodeProtocol.Hash(jpeg),Convert.ToBase64String(jpeg));
                                var verdict=await looker.JudgePage($"Browser task: {task}\nThe agent's final answer: {next.Value}\nDoes the page in the picture support that answer? Say yes only if the picture shows it; if not, say what the page shows instead.",[],frame,token);
                                answerCheck=new{verdict=verdict.Verdict,reason=verdict.Reason,judge=judgeName};
                            }catch(Exception e) when(e is not OperationCanceledException){answerCheck=new{verdict="unsure",reason="The answer could not be checked: "+e.Message,judge=judgeName};}
                        }
                        else answerCheck=new{verdict="unsure",reason="No model that reads images is set, so the answer was not checked against the page.",judge=""};
                        return JsonSerializer.Serialize(new{trace,observed=observation,summary=next.Value,answer_check=answerCheck,screenshot});
                    }
                    if(next.Op=="reload")await page.ReloadAsync();
                    else{
                        if(next.Control<1||next.Control>handles.Length)throw new InvalidDataException("Select a control from the latest observation.");
                        var element=handles[next.Control-1];
                        if(next.Op=="click")await element.ClickAsync();
                        else if(next.Op=="fill" && next.Value.Length<=500)await element.FillAsync(next.Value);
                        else throw new InvalidDataException("Unknown computer action.");
                    }
                    trace.Add($"{next.Op} {next.Control} {next.Value}");
                }finally{foreach(var handle in handles)await handle.DisposeAsync();}
            }
            throw new InvalidDataException("Computer-use action budget reached before completion.");
        },ct,live);
    }

    public static async Task<BrowserScenario[]> Review(CodeWorkspace scope,string path,string request,ICodeBrowserOperator model,CancellationToken ct,string? application=null)
    {
        BrowserScenario[]? scenarios=null;
        await CodeBrowserVerification.Interact(scope,path,async(page,token)=>{
            var (observation,handles)=await Observe(page);
            try{
                var input=observation;
                for(int attempt=0;attempt<2;attempt++){
                    try{
                        scenarios=await model.DesignReview(request,path,input,token);
                        foreach(var scenario in scenarios){
                            BrowserContract.Validate(scenario.Steps);
                            bool acted=false;
                            foreach(var step in scenario.Steps.Where(s=>!BrowserContract.ApplicationStep(s.Op))){
                                if(step.Op=="reload"){acted=true;continue;}
                                // The same locator the runner uses: plain CSS, visible elements only.
                                int found=await page.Locator("css="+step.Target).Filter(new(){Visible=true}).CountAsync();
                                // Until something on the page changes, every step reads the page as observed, so its target must be there.
                                if(!acted && step.Op!="empty" && found==0)
                                    throw new InvalidDataException("No element on the observed page matches "+step.Target+"; targets are CSS selectors of elements listed above.");
                                if(step.Op is "click" or "fill" or "double_click" or "click_if_enabled")acted=true;
                            }
                            var first=scenario.Steps[0];
                            if(first.Op is "click" or "fill" && await page.Locator(Controls).And(page.Locator("css="+first.Target)).CountAsync()!=1)
                                throw new InvalidDataException("The first action must identify exactly one observed control: "+first.Target);
                        }
                        break;
                    }catch(Exception e) when(e is PlaywrightException or InvalidDataException){
                        // A page with no buttons, fields or links has nothing to try: when no valid reading test comes back
                        // either, its own heading, text and visual checks stand on their own.
                        if(attempt==1 && handles.Length==0){scenarios=[];break;}
                        if(attempt==1)throw new InvalidDataException("Independent reviewer produced an unusable browser check: "+e.Message,e);
                        input=observation with{Text=observation.Text+"\nHost rejected the test design: "+e.Message};
                    }
                }
            }
            finally{foreach(var h in handles)await h.DisposeAsync();}
            return "Observed";
        },ct,application:application);
        if(scenarios is {Length:0})return [];
        if(scenarios is not {Length:>0 and <=4} || scenarios.Any(s=>s.Page!=path))throw new InvalidDataException("Independent reviewer did not supply an executable check for the observed page.");
        return BrowserContract.Parse(scope,JsonSerializer.Serialize(new BrowserContract(1,application,scenarios))).Scenarios;
    }
}
