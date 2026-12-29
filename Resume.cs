using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Markup;
using System.Text;
using System.Security.Cryptography;
using Map = System.Collections.Generic.Dictionary<string,object>;

partial class Quota {
    static JavaScriptSerializer Json(){return new JavaScriptSerializer{MaxJsonLength=64*1024*1024};}
    static string Str(Map obj,string key){return Convert.ToString(Get(obj,key),inv)??"";}
    static Map Obj(Map obj,string key){return Get(obj,key) as Map;}
    static Map[] Rows(Map obj){
        var list=Get(obj,"data") as System.Collections.IEnumerable;
        if(list==null)throw new InvalidDataException();
        return list.Cast<Map>().ToArray();
    }
    class RpcFail:Exception {public RpcFail(string detail):base(detail){}}
    class Rpc:IDisposable{
        Process p;
        Timer watch;
        JavaScriptSerializer json=Json();
        StreamWriter input;
        int seq;
        public Rpc(){
            var si=new ProcessStartInfo(FindCli(),"app-server --listen stdio://"){
                CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=dir,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                StandardOutputEncoding=new UTF8Encoding(false)
            };
            foreach(string k in si.EnvironmentVariables.Keys.Cast<string>().ToArray())
                if(k.StartsWith("CODEX_")&&k!="CODEX_HOME")si.EnvironmentVariables.Remove(k);
            p=Process.Start(si);
            try{
                p.BeginErrorReadLine();
                input=new StreamWriter(p.StandardInput.BaseStream,new UTF8Encoding(false)){AutoFlush=true};
                watch=new Timer(delegate{try{if(!p.HasExited)p.Kill();}catch{}},null,35000,Timeout.Infinite);
                Call("initialize",new {clientInfo=new {name="desktop_quota",title="Codex Quota",version="2.0"},capabilities=new{experimentalApi=true}});
                Send(new {method="initialized",@params=new {}});
            }catch{Dispose();throw;}
        }
        void Send(object message){input.WriteLine(json.Serialize(message));}
        Map Read(){
            string line=p.StandardOutput.ReadLine();
            if(line==null)throw new EndOfStreamException();
            var m=json.Deserialize<Map>(line);
            if(Get(m,"method")!=null&&Get(m,"id")!=null){
                // An unattended client never grants approval or supplies answers.
                Send(new {id=Get(m,"id"),error=new {code=-32601,message="No interactive approval in CodexQuota"}});
                needsInput=true;
            }
            return m;
        }
        public bool needsInput;
        public Map Call(string method,object args){
            watch.Change(35000,Timeout.Infinite);
            int id=++seq;
            Send(new {method=method,id=id,@params=args});
            for(;;){
                var m=Read();
                if(Get(m,"method")!=null||Str(m,"id")!=id.ToString(inv))continue;
                if(Obj(m,"error")!=null)throw new RpcFail(Str(Obj(m,"error"),"message"));
                return Obj(m,"result");
            }
        }
        public string Identity(){
            var a=Call("account/read",new {});
            var profile=Obj(a,"account");
            string id=Str(a,"userId")+"|"+Str(profile,"email");
            if(Str(profile,"type")!="chatgpt"||id=="|")throw new InvalidDataException();
            return id+"|"+Str(Obj(a,"workspaceRouting"),"chatgptAccountId")+"|"+Str(profile,"workspaceName");
        }
        public Meter[] Limits(){
            var r=Call("account/rateLimits/read",new {});
            var d=Obj(Obj(r,"rateLimitsByLimitId"),"codex")??Obj(r,"rateLimits");
            if(d==null || (Get(d,"limitId")!=null&&Str(d,"limitId")!="codex"))throw new InvalidDataException();
            var a=new Meter(Obj(d,"primary"));
            var b=new Meter(Obj(d,"secondary"));
            if(!a.remaining.HasValue&&!b.remaining.HasValue)throw new InvalidDataException();
            a.allowed=b.allowed=true.Equals(Get(r,"ordinaryUsageAllowed"));
            a.blocked=b.blocked=false.Equals(Get(r,"ordinaryUsageAllowed"))||Str(d,"rateLimitReachedType")!=""||true.Equals(Get(d,"spendControlReached"));
            return a.minutes==10080||b.minutes==300?new[]{b,a}:new[]{a,b};
        }
        public Map LastTurn(string tid){
            return Rows(Call("thread/turns/list",new {threadId=tid,limit=1,itemsView="notLoaded"})).FirstOrDefault();
        }
        public Map[] Queue(string tid){return Rows(Call("thread/queue/list",new {threadId=tid,limit=50}));}
        public Map CheckThread(string tid){
            return Rows(Call("thread/list",new {currentAccountOnly=true,includedThreadIds=new[]{tid},useStateDbOnly=true})).FirstOrDefault(t=>Str(t,"id")==tid);
        }
        public string WaitTurn(string tid){
            watch.Change(120000,Timeout.Infinite);
            for(;;){
                var m=Read();
                var args=Obj(m,"params");
                if(Str(m,"method")=="turn/started"&&Str(args,"threadId")==tid)
                    watch.Change(Timeout.Infinite,Timeout.Infinite);
                if(Str(m,"method")=="turn/completed"&&Str(args,"threadId")==tid){
                    if(needsInput)return "需要人工处理，请打开原会话检查。";
                    var turn=Obj(args,"turn");
                    if(Str(turn,"status")=="completed")return "本轮已结束，请在原会话查看结果。";
                    if(Limited(turn))return "本轮又遇到额度限制，请重新预约。";
                    return "本轮未完成，请在原会话查看原因。";
                }
            }
        }
        public void Dispose(){
            if(watch!=null)watch.Dispose();
            try{p.StandardInput.Close();if(!p.WaitForExit(2500))p.Kill();}catch{}
            p.Dispose();
        }
    }
    class Snapshot{
        public Meter[] Values;
        public string EmptyFor;
    }
    static Snapshot Query(Plan watching){
        using(var c=new Rpc()){
            var sample=new Snapshot{Values=c.Limits()};
            // Save the observation even when the next poll will occur after reset.
            if(watching!=null&&watching.Due==0&&watching.Phase=="wait"&&!watching.SawEmpty){
                try{
                    if((Empty(sample.Values)||watching.WasActive)&&c.Identity()==watching.Identity){
                        if(Empty(sample.Values))sample.EmptyFor=watching.Key;
                        else{
                            var turn=c.LastTurn(watching.Id);
                            if(Str(turn,"id")==watching.Turn&&Limited(turn))sample.EmptyFor=watching.Key;
                        }
                    }
                }catch{} // An inconclusive account or turn read cannot arm a plan.
            }
            return sample;
        }
    }
    void Accept(Snapshot sample){
        data=sample.Values;
        if(plan!=null&&plan.Phase=="wait"&&!plan.SawEmpty&&sample.EmptyFor==plan.Key&&sample.EmptyFor!=null){
            plan.SawEmpty=true;
            try{Commit(plan);}catch{storageFault=true;}
        }
    }
    static bool Empty(Meter[] ms){return ms!=null&&ms.Any(x=>x.blocked||x.remaining==0);}
    static bool Ready(Meter[] ms,DateTime now){
        return ms!=null&&ms.Length==2&&ms.All(x=>x.allowed&&!x.blocked&&x.remaining>0&&(!x.reset.HasValue||x.reset>now));
    }
    static bool Limited(Map turn){return Str(Obj(turn,"error"),"codexErrorInfo")=="usageLimitExceeded";}
    class Conversation{
        public string Id,Title,Folder,Identity;
        public long Updated;
        public override string ToString(){return DateTimeOffset.FromUnixTimeSeconds(Updated).LocalDateTime.ToString("MM-dd HH:mm")+"    "+Title;}
        public static Conversation From(Map t,string identity){
            string name=Str(t,"name").Trim();
            if(name=="")name=Str(t,"preview").Trim();
            name=name.Replace('\r',' ').Replace('\n',' ');
            if(name.Length>70)name=name.Substring(0,70)+"…";
            return new Conversation{Id=Str(t,"id"),Title=name==""?"未命名会话":name,Folder=Str(t,"cwd"),Identity=identity,Updated=Convert.ToInt64(Get(t,"updatedAt"))};
        }
    }
    static List<Conversation> Recent(){
        using(var c=new Rpc()){
            var identity=c.Identity();
            var list=new List<Conversation>();
            string cursor=null;
            do{
                var page=c.Call("thread/list",new {currentAccountOnly=true,limit=100,cursor=cursor,sortKey="updated_at",useStateDbOnly=true});
                foreach(var t in Rows(page)){
                    if(Str(t,"modelProvider")=="openai"&&!true.Equals(Get(t,"ephemeral"))&&Get(t,"parentThreadId")==null)
                        list.Add(Conversation.From(t,identity));
                }
                cursor=Str(page,"nextCursor");
            }while(cursor!=""&&list.Count<500);
            return list;
        }
    }
    public class Plan {
        public string Id,Title,Folder,Identity,Turn,Prompt,Phase,Note,Key,Submission;
        public long Due;
        public bool SawEmpty,WasActive;
        public string When(){return Due==0?"额度恢复后":new DateTime(Due,DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm");}
    }
    static readonly string planFile=Path.Combine(dir,"resume.dat");
    static void StorePlan(Plan j){
        if(j==null){File.Delete(planFile);return;}
        byte[] bytes=ProtectedData.Protect(Encoding.UTF8.GetBytes(Json().Serialize(j)),null,DataProtectionScope.CurrentUser);
        string tmp=planFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write(bytes,0,bytes.Length);f.Flush(true);}
            if(File.Exists(planFile))File.Replace(tmp,planFile,null);else File.Move(tmp,planFile);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    static Plan LoadPlan(){
        if(!File.Exists(planFile))return null;
        var j=Json().Deserialize<Plan>(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(planFile),null,DataProtectionScope.CurrentUser)));
        if(j==null||String.IsNullOrEmpty(j.Id)||String.IsNullOrWhiteSpace(j.Prompt))throw new InvalidDataException();
        if(j.Phase=="sending"||j.Phase=="running"){j.Phase="check";j.Note="上次执行被中断，请先查看原会话。为避免重复，不会补发。";}
        return j;
    }
    static Plan Create(Conversation t,long due,string prompt){
        using(var c=new Rpc()){
            if(c.Identity()!=t.Identity)throw new InvalidOperationException("登录账号改变，请刷新会话。");
            var thread=c.CheckThread(t.Id);
            if(thread==null||Str(thread,"cwd")!=t.Folder)throw new InvalidOperationException("会话已变化，请刷新列表。");
            if(c.Queue(t.Id).Length!=0)throw new InvalidOperationException("会话已有排队消息，请先处理。");
            var turn=c.LastTurn(t.Id);
            string turnId=Str(turn,"id");
            if(turnId=="")throw new InvalidOperationException("此会话还没有可恢复的对话。");
            bool empty=false;
            if(due==0){
                try{empty=Empty(c.Limits());}catch{}
            }
            return new Plan {Id=t.Id,Title=t.Title,Identity=t.Identity,Folder=t.Folder,Turn=turnId,
                WasActive=Get(turn,"completedAt")==null&&!Limited(turn),Key=Guid.NewGuid().ToString(),Due=due,
                SawEmpty=empty,Prompt=prompt,Phase="wait"};
        }
    }

    Plan plan;
    bool checking,storageFault;
    string transient="";
    MenuItem schedule;
    Window editor;
    Action repaint;
    DateTime recheck;
    void InitSchedule(ContextMenu menu){
        try{plan=LoadPlan();}catch{storageFault=true;}
        schedule=new MenuItem{FontWeight=FontWeights.SemiBold};
        schedule.Click+=delegate{OpenEditor();};
        menu.Items.Add(schedule);menu.Items.Add(new Separator());
        UpdatePlan();
    }
    string ShortState(){
        if(storageFault)return "请检查预约";
        if(plan==null)return "剩余额度";
        switch(plan.Phase){
            case "wait":return plan.Due>DateTime.UtcNow.Ticks?"已定时 "+new DateTime(plan.Due,DateTimeKind.Utc).ToLocalTime().ToString("HH:mm"):
                plan.Due==0&&!plan.SawEmpty?"监测额度中":"等待恢复";
            case "sending":return "正在提交";
            case "queued":return "已排队";
            case "running":return "正在恢复";
            case "done":return "已发送";
            default:return "请检查预约";
        }
    }
    string PlanState(){
        if(storageFault)return "无法读写预约文件，已暂停。请检查目录权限和 Windows 用户。";
        if(plan==null)return "";
        if(transient!="")return transient;
        if(plan.Phase!="wait")return plan.Note;
        if(plan.Due>DateTime.UtcNow.Ticks)return "已预约，到点后将再次核对额度。";
        if(plan.Due==0&&!plan.SawEmpty)return failed?"额度读取失败，稍后重试。":"监测中，等待检测到额度用尽。";
        return failed?"额度读取失败，稍后重试。":"等待两项额度均可用，再向原会话发送一次。";
    }
    void UpdatePlan(){
        Text("Caption").Text=ShortState();
        schedule.Header=plan==null?"预约恢复任务…":"任务恢复  ·  "+ShortState()+"…";
        if(repaint!=null)repaint();
    }
    void Commit(Plan j){
        StorePlan(j);
        plan=j;transient="";storageFault=false;UpdatePlan();
    }
    void Phase(Plan j,string phase,string note){
        w.Dispatcher.Invoke(new Action(delegate{
            if(plan!=j)throw new OperationCanceledException();
            j.Phase=phase;j.Note=note;transient="";
            try{StorePlan(j);}catch{storageFault=true;throw;}finally{UpdatePlan();}
        }));
    }
    void Retry(string message){w.Dispatcher.Invoke(new Action(delegate{transient=message;UpdatePlan();}));}
    static bool Eligible(Plan j,DateTime now,Meter[] meters){
        return j.Phase=="wait"&&j.Due<=now.Ticks&&(j.Due!=0||j.SawEmpty)&&Ready(meters,now);
    }
    static string BlockReason(Plan j,Map turn){
        if(Str(turn,"id")!=j.Turn)return "会话中已有新一轮消息，旧预约已暂停。";
        if(j.WasActive&&Str(turn,"status")=="completed"&&j.Due==0)return "原任务已正常结束，未发送自动恢复指令。";
        return "";
    }
    void DispatchPlan(Plan j){
        using(var c=new Rpc()){
            if(c.Identity()!=j.Identity){Retry("账号或工作区已切换，等待切回原账号。");return;}
            var t=c.CheckThread(j.Id);
            if(t==null||Str(t,"cwd")!=j.Folder||Str(t,"modelProvider")!="openai"||!Directory.Exists(j.Folder)){
                Phase(j,"check","未找到原会话或工作目录，请检查后重新预约。");return;
            }
            if(j.Phase=="wait"){
                var ms=c.Limits();
                if(!Eligible(j,DateTime.UtcNow,ms)){Retry("");return;}
                if(c.Queue(j.Id).Length!=0){Phase(j,"check","此会话已有排队消息，已暂停预约。");return;}
                var turn=c.LastTurn(j.Id);
                var why=BlockReason(j,turn);
                if(why!=""){Phase(j,"check",why);return;}
                // Commit before the first write to Codex. Never replay an ambiguous submission.
                Phase(j,"sending","正在提交到原会话…");
                var reply=c.Call("thread/queue/add",new {threadId=j.Id,clientUserMessageId=j.Key,
                    input=new[]{new {type="text",text=j.Prompt,text_elements=new object[0]}}});
                j.Submission=Str(Obj(reply,"queuedSubmission"),"id");
                if(j.Submission=="")throw new InvalidDataException();
                Phase(j,"queued","已进入 Codex 队列，等待原会话接收。");
            }
            if(j.Phase!="queued")return;
            var q=c.Queue(j.Id);
            if(!q.Any(x=>Str(x,"id")==j.Submission)){
                Phase(j,"done","指令已送入 Codex，队列已移除该条目。请在原会话查看进度。");return;
            }
            if(q.Length!=1){Retry("原会话还有其他排队消息，请在 Codex 查看。");return;}
            if(!Ready(c.Limits(),DateTime.UtcNow)){Retry("已排队，等额度可用后再唤起会话。");return;}
            // A live desktop writer consumes its queue itself. A dormant thread needs a host.
            try{
                c.Call("thread/resume",new {threadId=j.Id,excludeTurns=true});
            }catch(RpcFail e){
                if(e.Message.IndexOf("active writer",StringComparison.OrdinalIgnoreCase)<0){Phase(j,"check","指令已排队，但未能唤起会话。请在 Codex 打开原会话，不要重复提交。");return;}
                for(int i=0;i<6;i++){
                    Thread.Sleep(2500);
                    if(!c.Queue(j.Id).Any(x=>Str(x,"id")==j.Submission)){
                        Phase(j,"done","指令已交给 Codex，请在原会话查看进度。");return;
                    }
                }
                Retry("已排队，等待桌面端接收。请勿重复发送。");return;
            }
            Phase(j,"running","已唤起原会话，正在后台执行。请保持小窗运行。");
            string result=c.WaitTurn(j.Id);
            Phase(j,result.StartsWith("本轮已结束")?"done":"check",result);
        }
    }
    async void CheckPlan(){
        UpdatePlan();
        if(storageFault||checking||plan==null||failed||data==null)return;
        var j=plan;
        var now=DateTime.UtcNow;
        if(j.Phase!="queued"&&!Eligible(j,now,data))return;
        checking=true;UpdatePlan();
        try{await Task.Run(delegate{DispatchPlan(j);});}
        catch(Exception e){
            if(!storageFault){
                if(j.Phase=="sending"||j.Phase=="running"){
                    j.Phase="check";j.Note="连接中断或提交未确认，已停止重发。请检查原会话。";
                    try{Commit(j);}catch{storageFault=true;}
                }else transient=e is RpcFail?"Codex 暂不能处理此会话，将自动重试。":"连接失败，将在下次刷新时重试。";
            }
        }finally{checking=false;UpdatePlan();}
    }
    void ScheduleTick(){
        if(plan==null||checking||storageFault||busy)return;
        var now=DateTime.UtcNow;
        if(plan.Phase=="wait"&&plan.Due>0&&plan.Due<=now.Ticks&&recheck<new DateTime(plan.Due,DateTimeKind.Utc)){
            recheck=now;Refresh();
        }
    }
    void OpenEditor(){
        if(editor!=null){if(editor.WindowState==WindowState.Minimized)editor.WindowState=WindowState.Normal;editor.Activate();return;}
        Window win;
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("resume.xaml"))
            win=(Window)XamlReader.Load(stream);
        editor=win;
        win.Closed+=delegate{editor=null;repaint=null;};
        var sessions=(ComboBox)win.FindName("Sessions");
        var reload=(Button)win.FindName("Reload");
        var detail=(TextBlock)win.FindName("Detail");
        var auto=(RadioButton)win.FindName("AutoMode");
        var timed=(RadioButton)win.FindName("TimedMode");
        var date=(DatePicker)win.FindName("Day");
        var time=(TextBox)win.FindName("Moment");
        var prompt=(TextBox)win.FindName("Command");
        var submit=(Button)win.FindName("Submit");
        var back=(Button)win.FindName("Back");
        var hint=(TextBlock)win.FindName("Hint");
        var form=(FrameworkElement)win.FindName("Form");
        var receipt=(FrameworkElement)win.FindName("Receipt");
        var info=(TextBlock)win.FindName("Info");
        var body=(TextBox)win.FindName("Body");
        var state=(TextBlock)win.FindName("State");
        var meters=(TextBlock)win.FindName("Meters");
        var modeHint=(TextBlock)win.FindName("ModeHint");
        var initial=DateTime.Now.AddMinutes(30);
        date.SelectedDate=initial.Date;time.Text=initial.ToString("HH:mm");
        date.DisplayDateStart=DateTime.Today;
        bool loading=false,saving=false;
        Action mode=delegate{
            bool at=timed.IsChecked==true;
            date.IsEnabled=time.IsEnabled=at;
            modeHint.Text=at?"按本机时间执行。到点额度不足，会等到两项均可用。":"检测到任一额度用尽后，等两项均恢复可用再发一次。";
        };
        auto.Checked+=delegate{mode();};timed.Checked+=delegate{mode();};mode();
        sessions.SelectionChanged+=delegate{
            var t=sessions.SelectedItem as Conversation;
            detail.Text=t==null?"请选择需要继续的会话":t.Folder+"    ·    "+t.Id.Substring(0,8);
            detail.ToolTip=t==null?null:t.Title+"\n"+t.Folder+"\n"+t.Id;
            submit.IsEnabled=t!=null&&!loading&&!saving;
            hint.Text="";
        };
        Action refreshList=async delegate{
            if(loading)return;
            loading=true;submit.IsEnabled=reload.IsEnabled=false;
            sessions.ItemsSource=null;detail.Text="正在读取当前账号的本地会话…";
            try{
                var list=await Task.Run(new Func<List<Conversation>>(Recent));
                sessions.ItemsSource=list;
                detail.Text=list.Count==0?"未找到可用会话":"按最近更新排序，共 "+list.Count+" 个会话";
            }catch{detail.Text="读取失败，请确认 Codex 已登录后刷新。";}
            finally{loading=false;reload.IsEnabled=true;submit.IsEnabled=sessions.SelectedItem!=null;}
        };
        repaint=delegate{
            meters.Text=data==null||failed?"额度待更新":Empty(data)?"额度已用尽":Ready(data,DateTime.UtcNow)?"额度可用":"额度待更新";
            bool view=plan!=null||storageFault;
            form.Visibility=view?Visibility.Collapsed:Visibility.Visible;
            receipt.Visibility=view?Visibility.Visible:Visibility.Collapsed;
            if(view){
                info.Text=plan==null?"无法加载预约":plan.Title+"\n"+plan.When()+"   ·   "+plan.Folder;
                state.Text=PlanState();
                if(body.Text!=(plan==null?"":plan.Prompt))body.Text=plan==null?"":plan.Prompt;
                bool pending=plan!=null&&plan.Phase=="wait";
                submit.Content=storageFault?"关闭":pending?"取消预约":plan.Phase=="queued"||plan.Phase=="running"||plan.Phase=="sending"?"处理中…":"新建预约";
                submit.IsEnabled=storageFault||(!checking&&(pending||plan.Phase=="done"||plan.Phase=="check"));
                back.Content="关闭";
            }else{
                back.Content="取消";submit.Content=saving?"正在保存…":"保存预约";
                submit.IsEnabled=!loading&&!saving&&sessions.SelectedItem!=null;
            }
        };
        back.Click+=delegate{win.Close();};
        win.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs e){if(saving)e.Cancel=true;};
        submit.Click+=async delegate{
            hint.Text="";
            if(storageFault){win.Close();return;}
            if(plan!=null){
                if(checking)return;
                bool cancel=plan.Phase=="wait";
                if(cancel&&MessageBox.Show(win,"取消此预约？指令将不会发送。","任务恢复",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
                try{Commit(null);}catch{hint.Text="无法移除本地预约。";return;}
                if(cancel){win.Close();return;}
                prompt.Text="请从上次中断的位置继续原任务。先核对已完成的工作，避免重复操作。如果任务已经完成，请只说明结果。";
                refreshList();return;
            }
            var selected=sessions.SelectedItem as Conversation;
            if(selected==null||saving)return;
            long due=0;
            if(timed.IsChecked==true){
                DateTime local;
                if(!date.SelectedDate.HasValue||!DateTime.TryParseExact(date.SelectedDate.Value.ToString("yyyy-MM-dd",inv)+" "+time.Text.Trim(),
                   new[]{"yyyy-MM-dd H:mm","yyyy-MM-dd HH:mm"},inv,DateTimeStyles.None,out local)||local<=DateTime.Now||TimeZoneInfo.Local.IsInvalidTime(local)){
                    hint.Text="请选择未来日期并输入时间，例如 18:30。";return;}
                due=local.ToUniversalTime().Ticks;
            }
            string command=prompt.Text.Trim();
            if(command==""){hint.Text="请输入要发给 Codex 的指令。";return;}
            saving=true;form.IsEnabled=false;back.IsEnabled=false;repaint();
            try{
                var job=await Task.Run(delegate{return Create(selected,due,command);});
                Commit(job);
                recheck=DateTime.MinValue;
                Refresh();
            }catch(InvalidOperationException ex){hint.Text=ex.Message;}
            catch{hint.Text="保存失败，请检查登录状态、会话和目录权限。";}
            finally{saving=false;form.IsEnabled=back.IsEnabled=true;if(repaint!=null)repaint();}
        };
        repaint();
        ((FrameworkElement)win.Content).MaxHeight=Math.Max(320,SystemParameters.WorkArea.Height-68);
        win.Show();win.Activate();
        if(plan==null&&!storageFault)win.Dispatcher.BeginInvoke(refreshList);
    }
}
