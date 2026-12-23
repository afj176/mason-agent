using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Mason;
public sealed partial class MainWindow
{
    CancellationTokenSource? aiOperation { get; set { field = value; if (value == null) AiIdle?.Invoke(); } }
    /// <summary>Raised when the request that was going on has ended, in Coding, in Chat or in a connection check.</summary>
    event Action? AiIdle;
    readonly Dictionary<Guid,string> aiSessionKeys = [];
    FrameworkElement BuildAiConnections()
    {
        var list = new ListView { SelectionMode=ListViewSelectionMode.Single, HorizontalContentAlignment=HorizontalAlignment.Stretch, MaxHeight=300 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list,"Saved local AI connections");
        list.ItemTemplate=(DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><StackPanel Spacing='4' Padding='8'><TextBlock Text='{Binding Name}' FontWeight='SemiBold'/><TextBlock Text='{Binding EndpointLabel}' FontSize='12' TextTrimming='CharacterEllipsis'/><TextBlock Text='{Binding Model}' FontSize='12' TextTrimming='CharacterEllipsis'/><TextBlock Text='{Binding Health}' FontSize='11' Opacity='0.8' TextTrimming='CharacterEllipsis'/></StackPanel></DataTemplate>");
        var name = new TextBox { Header="Name" };
        var endpoint = new TextBox { Header="Local server URL" };
        var model = new TextBox { Header="Exact model ID" };
        var picker = new ComboBox { Header="Models reported by this server", HorizontalAlignment=HorizontalAlignment.Stretch };
        endpoint.PlaceholderText="For example, http://127.0.0.1:11434/ for Ollama";model.PlaceholderText="Choose from the list above or type the server's model ID";
        var key = new PasswordBox { Header="API key (optional)" };
        var remember = BrandControl(new CheckBox { Content="Remember API key for this Windows account" });
        var report = new TextBox { IsReadOnly=true, AcceptsReturn=true, TextWrapping=TextWrapping.Wrap, MinHeight=150 };
        // Shown once the saved connection has passed a check for some use.
        var connectedPose = MascotImage(PoseConnected, 72, "connection verified"); connectedPose.HorizontalAlignment = HorizontalAlignment.Left; connectedPose.Visibility = Visibility.Collapsed;
        List<AiEndpointProfile> saved;
        string? unread=null; var unreadLine=Text("",13); unreadLine.TextWrapping=TextWrapping.Wrap;
        try { saved=Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; }
        catch(Exception e) { saved=[]; unread=e.Message; }
        // A change starts from the file as it is now: mason in a terminal may have saved a connection since this page was opened.
        List<AiEndpointProfile> Now()=>Store.ToChange<List<AiEndpointProfile>>("ai-connections.json") ?? [];
        AiEndpointProfile? selected=null;
        CancellationTokenSource? running=null;
        var fields=Stack(name,endpoint,picker,model,key,remember);
        var mutations=new StackPanel { Orientation=Orientation.Horizontal, Spacing=8 };
        var probes=new StackPanel { Orientation=Orientation.Horizontal, Spacing=8 };
        var capabilityRows=new StackPanel{Spacing=4};var editHeading=Text("New connection",21);
        var editStatus=Text("",12);
        bool Dirty()=>selected==null||name.Text.Trim()!=selected.Name||endpoint.Text.Trim()!=selected.Endpoint||model.Text.Trim()!=selected.Model||key.Password!=aiSessionKeys.GetValueOrDefault(selected.Id,"")||remember.IsChecked!=(selected.Secret.Length>0);
        void Edited(){bool dirty=Dirty();editStatus.Text=dirty?"Unsaved changes · Test & save checks the server and saves in one step.":"Saved · the checks on the right are dated results, not a live status.";foreach(var button in probes.Children.OfType<Button>())button.IsEnabled=!dirty&&running==null;}
        foreach(var box in new[]{name,endpoint,model})box.TextChanged+=(_,_)=>Edited();key.PasswordChanged+=(_,_)=>Edited();remember.Checked+=(_,_)=>Edited();remember.Unchecked+=(_,_)=>Edited();
        string Purpose(AiCapability c) => c switch { AiCapability.Models => "Lists model IDs; this doesn't test inference", _ => "Chat and code" };
        AiCapability[] Shown()=>[AiCapability.Models,AiCapability.Chat];
        void ShowChecks()
        {
            editHeading.Text=selected?.Name??"New connection";
            capabilityRows.Children.Clear();
            foreach(var capability in Shown()){
                var observation=selected?.Checks.LastOrDefault(c=>c.Capability==capability);
                var row=SurfaceCard(Toolbar(Text(capability.ToString(),12),Badge(observation==null?"Not checked":AiCheck.Label(observation.State)),Text(observation?.At.LocalDateTime.ToString("g")??"—",11)));row.Padding=new Thickness(10,7,10,7);ToolTipService.SetToolTip(row,observation==null?"No result yet":observation.At.LocalDateTime.ToString("g")+" · "+observation.Detail);capabilityRows.Children.Add(row);
            }
            unreadLine.Text=unread??""; unreadLine.Visibility=unread==null?Visibility.Collapsed:Visibility.Visible;
            if (unread!=null) { report.Text=unread; return; }
            var ready=selected?.Checks.Where(x=>x.State=="Passed" && x.Capability==AiCapability.Chat).Select(x=>Purpose(x.Capability)).ToArray() ?? [];
            connectedPose.Visibility=ready.Length>0?Visibility.Visible:Visibility.Collapsed;
            report.Text=(ready.Length>0 ? "Ready for: "+string.Join("; ",ready) : "Nothing verified yet. Test & save runs the checks.")+"\n\n"+
                string.Join("\n\n",Shown().Select(c=> {
                    var r=selected?.Checks.LastOrDefault(x=>x.Capability==c);
                    var state=r?.State switch { "Passed"=>"Server answered", "Unavailable"=>"Not offered by this server", null=>"Not checked", _=>"Needs attention: "+r.State };
                    return $"{c}: {state}\n{Purpose(c)}"+(r==null ? "" : $"\nChecked {r.At.ToLocalTime():g}\n{r.Detail}");
                }));
        }
        void Refresh(AiEndpointProfile? target) { list.ItemsSource=null; list.ItemsSource=saved.ToList(); list.SelectedItem=target; }
        void NotifyProfiles() { ModelsChanged?.Invoke(); }
        void Enable(bool enabled) { list.IsEnabled=enabled; foreach(var panel in new[]{fields,mutations,probes}) foreach(var c in panel.Children.OfType<Control>()) c.IsEnabled=enabled; }
        refreshAiConnectionList=()=> {
            var id=selected?.Id;
            try { saved=Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; unread=null; Refresh(saved.FirstOrDefault(x=>x.Id==id)); ShowChecks(); }
            catch(Exception e) { unread=e.Message; ShowChecks(); }
        };
        selectManagedAiConnection=id=>list.SelectedItem=saved.FirstOrDefault(p=>p.Id==id);
        list.SelectionChanged+=(_,_)=> {
            selected=list.SelectedItem as AiEndpointProfile;
            name.Text=selected?.Name ?? "Local AI connection"; endpoint.Text=selected?.Endpoint ?? ""; model.Text=selected?.Model ?? "";
            key.Password=""; remember.IsChecked=false;
            picker.ItemsSource=selected?.Checks.LastOrDefault(x=>x.Capability==AiCapability.Models && x.State=="Passed")?.Models ?? [];
            picker.SelectedItem=model.Text;
            if(selected!=null) try { key.Password=aiSessionKeys.GetValueOrDefault(selected.Id) ?? Store.Unprotect(selected.Secret); aiSessionKeys[selected.Id]=key.Password; remember.IsChecked=selected.Secret.Length>0; }
            catch { aiSessionKeys[selected.Id]=""; report.Text="The saved API key couldn't be decrypted. Enter it again and save."; return; }
            ShowChecks();Edited();
        };
        picker.SelectionChanged+=(_,_)=> { if(picker.SelectedItem is string id) model.Text=id; };
        // X1: per-connection generation settings for the coding agent (Goose's model settings panel).
        NumberBox Number(string header,double min,double max,double step,string help)=>new NumberBox{Header=header,Minimum=min,Maximum=max,SmallChange=step,LargeChange=step*10,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact,PlaceholderText="Model default",Value=double.NaN,Description=help};
        var temperature=Number("Temperature",0,2,.05,"Lower is more deterministic. Coding usually works best at 0–0.3.");
        var topP=Number("Top P",0,1,.05,"Nucleus sampling cut-off.");var topK=Number("Top K",0,500,1,"Candidates per token; 0 turns it off.");
        var minP=Number("Min P",0,1,.01,"Drops tokens below this share of the best one.");var repeat=Number("Repeat penalty",0,3,.05,"Above 1 discourages loops.");
        var seed=Number("Seed",-1,int.MaxValue,1,"Fixed seed for repeatable runs.");
        double? Value(NumberBox box)=>double.IsNaN(box.Value)?null:box.Value;
        CodeSampling? SamplingFields(){var s=new CodeSampling(Value(temperature),Value(topP),Value(topK) is {} k?(int)k:null,Value(minP),Value(repeat),Value(seed) is {} sd?(int)sd:null);return s.Empty?null:s;}
        void ShowSampling(CodeSampling? s){temperature.Value=s?.Temperature??double.NaN;topP.Value=s?.TopP??double.NaN;topK.Value=s?.TopK??double.NaN;minP.Value=s?.MinP??double.NaN;repeat.Value=s?.RepeatPenalty??double.NaN;seed.Value=s?.Seed??double.NaN;}
        // An empty field shows what is used instead: what the running server says, or what the model's author recommends.
        async void ShowDefaults(AiEndpointProfile? profile)
        {
            void Write(CodeSampling? server,CodeSampling? author){foreach(var (box,name) in new[]{(temperature,"temperature"),(topP,"top_p"),(topK,"top_k"),(minP,"min_p"),(repeat,"repeat_penalty")})box.PlaceholderText=EmptySetting(name,server,author);}
            Write(null,null); if(profile==null || loadedPreview!=null)return;
            var said=await AuthorSampling(profile); if(selected!=profile)return; Write(null,said);
            try { using var client=new LocalAiClient(); var info=await client.ChatServer(profile,KeyOf(profile),default); if(selected==profile)Write(info.Sampling,said); }
            catch(Exception e) when(e is HttpRequestException or InvalidOperationException or IOException or OperationCanceledException or ArgumentException or System.Text.Json.JsonException){}
        }
        list.SelectionChanged+=(_,_)=>{ShowSampling(selected?.Sampling);ShowDefaults(selected);};
        AiEndpointProfile SaveFields()
        {
            if(aiOperation!=null) throw new InvalidOperationException("Finish or cancel the active AI request first.");
            var uri=LocalAiClient.ValidateEndpoint(endpoint.Text);
            if(string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("Enter a connection name.");
            bool same=selected!=null&&selected.Endpoint==uri.AbsoluteUri&&selected.Model==model.Text.Trim();
            var p=new AiEndpointProfile { Id=selected?.Id ?? Guid.NewGuid(), Name=name.Text.Trim(), Endpoint=uri.AbsoluteUri, Model=model.Text.Trim(), Sampling=SamplingFields(),ManagedCapability=same?selected!.ManagedCapability:null,Secret=remember.IsChecked==true ? Store.Protect(key.Password) : "",
                Checks=selected!=null && selected.Endpoint==uri.AbsoluteUri && key.Password==(aiSessionKeys.GetValueOrDefault(selected.Id) ?? Store.Unprotect(selected.Secret)) ? selected.Checks.Where(x=>x.Capability==AiCapability.Models || selected.Model==model.Text.Trim()).ToList() : [] };
            var next=Now().Where(x=>x.Id!=p.Id).Append(p).ToList(); Store.Write("ai-connections.json",next); saved=next; unread=null; aiSessionKeys[p.Id]=key.Password; Refresh(p); NotifyProfiles();Edited();
            return p;
        }
        async Task<AiCheck?> RunCheck(AiCapability capability)
        {
            if(selected is not {} p)return null;
            using var cancellation=new CancellationTokenSource(); running=aiOperation=cancellation; Enable(false); report.Text=$"Checking {capability} at {p.Endpoint}…";
            try {
                using var client=new LocalAiClient(); var result=await client.Check(p,capability,aiSessionKeys.GetValueOrDefault(p.Id,""),cancellation.Token);
                var updated=p with { Checks=p.Checks.Where(x=>x.Capability!=capability).Append(result).ToList() };
                var next=Now().Select(x=>x.Id==p.Id ? updated : x).ToList(); Store.Write("ai-connections.json",next); saved=next; Refresh(updated); ShowChecks(); NotifyProfiles();
                if(result.State=="Passed"&&capability==AiCapability.Chat)_=ModelAbilities.RememberDeclaration(updated,aiSessionKeys.GetValueOrDefault(p.Id,""));
                return result;
            } catch(OperationCanceledException) { report.Text="Check cancelled. Previous results are kept. The server may still be finishing the request."; return null; }
            catch(Exception e) { report.Text="The check couldn't complete: "+e.Message; return null; }
            finally { running=aiOperation=null; Enable(true);Edited(); }
        }
        // §15: a server on another computer of the local network is used only once the user adds it here, with its own key.
        async Task<bool> ConfirmRemote()
        {
            var text=endpoint.Text.Trim();
            if(!Mason.Code.RemoteModelServers.IsRemote(text)||Mason.Code.RemoteModelServers.Added(text))return true;
            var ask=new ContentDialog{XamlRoot=root.XamlRoot,RequestedTheme=root.RequestedTheme,Title="Use a model server on another computer?",
                Content=new TextBlock{Text=Mason.Code.RemoteModelServers.Root(text)+" is not on this computer. Mason will send your requests to it"+(key.Password.Length>0?", and the API key above to that host only.":".")+" It is marked as remote wherever it is listed.",TextWrapping=TextWrapping.Wrap},
                PrimaryButtonText="Add server",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary};
            if(await ask.ShowAsync()!=ContentDialogResult.Primary)return false;
            try{Mason.Code.RemoteModelServers.Add(text,key.Password);return true;}
            catch(Exception e) when(e is ArgumentException or IOException or UnauthorizedAccessException){await Notice("AI connection",e.Message);return false;}
        }
        // One pass: save, list the server's models, pick one if needed, then check that it answers.
        var testAndSave=Button("Test & save",async(_,_)=> {
            if(!await ConfirmRemote())return;
            try{SaveFields();}catch(Exception e){await Notice("AI connection",e.Message);return;}
            var listing=await RunCheck(AiCapability.Models);
            if(listing?.State=="Passed"){picker.ItemsSource=listing.Models??[];if(model.Text.Trim().Length==0&&listing.Models is {Length:>0} ids){model.Text=ids[0];picker.SelectedItem=ids[0];try{SaveFields();}catch(Exception e){await Notice("AI connection",e.Message);return;}}}
            if(model.Text.Trim().Length==0){report.Text="The server is reachable. Choose a model ID, then Test & save again.";return;}
            var result=await RunCheck(AiCapability.Chat);
            if(result?.State=="Passed")report.Text="Ready. Pick it in the title bar.\n\n"+report.Text;
        },true);
        mutations.Children.Add(testAndSave);
        mutations.Children.Add(Button("Save only",async(_,_)=> { if(!await ConfirmRemote())return; try{SaveFields();}catch(Exception e){await Notice("AI connection",e.Message);} }));
        mutations.Children.Add(Button("Remove",async(_,_)=> {
            if(selected==null) return;
            if(aiOperation!=null) { await Notice("AI request active","Finish or cancel the active request first."); return; }
            try { var next=Now().Where(x=>x.Id!=selected.Id).ToList(); Store.Write("ai-connections.json",next); aiSessionKeys.Remove(selected.Id); saved=next; Refresh(null); ShowChecks(); NotifyProfiles(); }
            catch(Exception e) { await Notice("AI connection",e.Message); }
        }));
        mutations.Children.Add(Button("Revert edits",(_,_)=>{var prior=selected;Refresh(null);Refresh(prior);Edited();}));
        // Two checks: the model list, and a short test reply.
        Button Probe(Func<AiCapability> capability)=>Button("",async(_,_)=> {
            if(aiOperation!=null) { await Notice("AI request active","Finish or cancel the active request first."); return; }
            if(selected==null || Dirty()) { await Notice("Save changes","Use Test & save, or save before running a single check. Checks use saved settings."); return; }
            await RunCheck(capability());
        });
        var listProbe=Probe(()=>AiCapability.Models);listProbe.Content="Check model list";probes.Children.Add(listProbe);
        var useProbe=Probe(()=>AiCapability.Chat);useProbe.Content="Check chat";probes.Children.Add(useProbe);
        var stop=Button("Cancel check",(_,_)=>running?.Cancel());
        // Servers already running on this PC, found by asking each well-known port for its model list.
        var foundList=new StackPanel{Spacing=6};var foundStatus=Text("",12);
        async Task Detect()
        {
            foundStatus.Text="Looking for local servers…";foundList.Children.Clear();
            try
            {
                using var client=new LocalAiClient();var servers=await client.Detect(CancellationToken.None);
                foreach(var server in servers)
                {
                    bool known=saved.Any(p=>p.Endpoint==server.Endpoint);
                    var add=Button(known?"Saved":"Add",(_,_)=>{Refresh(null);name.Text=server.Name;endpoint.Text=server.Endpoint;picker.ItemsSource=server.Models;model.Text=server.Models.FirstOrDefault()??"";picker.SelectedItem=model.Text;ShowChecks();Edited();editStatus.Text="Prefilled from "+server.Name+". Choose the model, then Test & save.";});
                    add.IsEnabled=!known;
                    var row=SurfaceCard(Toolbar(Stack(Text(server.Name,13),Text(server.Endpoint+" · "+server.Models.Length+(server.Models.Length==1?" model":" models"),11)),add));row.Padding=new Thickness(10,6,10,6);foundList.Children.Add(row);
                }
                foundStatus.Text=servers.Length==0?"No servers answered on the usual ports (Ollama, LM Studio, llama.cpp, vLLM, Jan and others).":"";
            }
            catch(Exception e){foundStatus.Text="Couldn't scan local ports: "+e.Message;}
        }
        root.Unloaded+=(_,_)=>running?.Cancel(); Refresh(null); ShowChecks();
        var resetSampling=Button("Use model defaults",(_,_)=>ShowSampling(null));
        var sampling=new Expander{Header="Coding generation",HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,
            Content=Stack(Muted("Applied to the coding agent's actions with this connection. Reviews keep their own settings. Save the connection to keep changes.",12),FormGrid(temperature,topP,topK,minP,repeat,seed),resetSampling)};
        var editor=ScrollPage(Stack(editHeading,Text("A connection points the agent at a model server running on this PC. Mason doesn't start or stop servers it didn't launch.",13),fields,sampling,editStatus,ScrollTools(mutations)));
        var capabilityPanel=ScrollPage(Stack(Text("Dated results from short synthetic requests. No project content is sent.",12),connectedPose,capabilityRows,ScrollTools(probes),stop,new Expander{Header="Check details",Content=report,HorizontalAlignment=HorizontalAlignment.Stretch,IsExpanded=true}));
        var inventory=Stack(Text("Found on this PC",16),foundList,foundStatus,Button("Scan again",async(_,_)=>await Detect()),Text("Saved connections",16),unreadLine,list,Button("New connection",(_,_)=>{Refresh(null);ShowChecks();Edited();}));
        bool detected=false;inventory.Loaded+=async(_,_)=>{if(detected)return;detected=true;await Detect();};
        var content=InspectorLayout(editor,capabilityPanel,"Checks");
        var layout=new Grid{ColumnSpacing=16,RowSpacing=12};layout.ColumnDefinitions.Add(new(){Width=new GridLength(280)});layout.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});layout.RowDefinitions.Add(new(){Height=GridLength.Auto});layout.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        var inventoryScroll=ScrollPage(inventory);
        layout.Children.Add(inventoryScroll);layout.Children.Add(content);
        layout.SizeChanged+=(_,_)=>{bool narrow=layout.ActualWidth<980;layout.ColumnDefinitions[0].Width=narrow?new GridLength(0):new GridLength(280);Grid.SetColumn(inventoryScroll,narrow?1:0);Grid.SetRowSpan(inventoryScroll,narrow?1:2);Grid.SetColumn(content,1);Grid.SetRow(content,narrow?1:0);Grid.SetRowSpan(content,narrow?1:2);inventoryScroll.MaxHeight=narrow?260:double.PositiveInfinity;list.MaxHeight=narrow?140:500;};Edited();return layout;
    }
}
