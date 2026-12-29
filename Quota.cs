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
using System.Runtime.InteropServices;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Windows.Interop;
using Microsoft.Win32;
using Map = System.Collections.Generic.Dictionary<string,object>;
using Screen = System.Windows.Forms.Screen;

partial class Quota {
    static readonly string dir=AppDomain.CurrentDomain.BaseDirectory;
    static readonly string exe=Assembly.GetExecutingAssembly().Location;
    static readonly string startup=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup),"Codex 额度.lnk");
    static readonly string settings=Path.Combine(dir,"display.txt");
    static readonly CultureInfo inv=CultureInfo.InvariantCulture;
    static string cli;
    static string FindCli(){
        if(File.Exists(cli)) return cli;
        try{
            using(var k=Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
            foreach(var n in k.GetSubKeyNames().Where(s=>s.StartsWith("OpenAI.Codex_") && s.EndsWith("__2p2nqsd0c76g0")).OrderByDescending(s=>s)){
                using(var sub=k.OpenSubKey(n)){
                    string root=sub.GetValue("PackageRootFolder") as string;
                    if(root==null)continue;
                    string file=Path.Combine(root,@"app\resources\codex.exe");
                    if(File.Exists(file))return cli=file;
                }
            }
        }catch{}
        foreach(var p in Process.GetProcessesByName("codex")){
            try{string file=p.MainModule.FileName;if(file.EndsWith(@"\app\resources\codex.exe",StringComparison.OrdinalIgnoreCase)&&File.Exists(file))return cli=file;}catch{}finally{p.Dispose();}
        }
        throw new FileNotFoundException();
    }
    static object Get(Map d,string name){object value;return d!=null&&d.TryGetValue(name,out value)?value:null;}
    class Meter{
        public double? remaining;
        public DateTime? reset;
        public int minutes;
        public bool blocked,allowed;
        public Meter(Map data){
            var used=Get(data,"usedPercent");
            if(used!=null)remaining=Math.Min(100,Math.Max(0,100-Convert.ToDouble(used,inv)));
            var ts=Get(data,"resetsAt");
            if(ts!=null && Convert.ToInt64(ts)>0)reset=DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(ts)).UtcDateTime;
            minutes=Convert.ToInt32(Get(data,"windowDurationMins"));
        }
    }
    Window w;
    T C<T>(string name) where T:FrameworkElement{return (T)w.FindName(name);}
    TextBlock Text(string name){return C<TextBlock>(name);}
    Meter[] data;
    bool busy,failed;
    DateTime next,last;
    Button options;
    Window handle;
    int transparency=50;
    bool anchored=true;
    Point custom;
    const int GWL_EXSTYLE=-20, WS_EX_TRANSPARENT=0x20, WS_EX_NOACTIVATE=0x08000000, WS_EX_TOOLWINDOW=0x80;
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h,int index);
    [DllImport("user32.dll", SetLastError=true)] static extern int SetWindowLong(IntPtr h,int index,int value);
    static void StyleWindow(Window target,int extra){
        IntPtr h=new WindowInteropHelper(target).Handle;
        int flags=GetWindowLong(h,GWL_EXSTYLE)|extra|WS_EX_TOOLWINDOW;
        SetWindowLong(h,GWL_EXSTYLE,flags);
        if((GetWindowLong(h,GWL_EXSTYLE)&flags)!=flags)throw new System.ComponentModel.Win32Exception();
    }
    MenuItem status;
    DispatcherTimer clock;
    static Brush ColorOf(string hex){return (Brush)new BrushConverter().ConvertFromString(hex);}
    readonly Brush[] colors={ColorOf("#78F5D2"),ColorOf("#BBC5FF"),ColorOf("#FFB774"),ColorOf("#FF8387"),ColorOf("#F2F6FF")};
    void Draw(){
        DateTime now=DateTime.UtcNow;
        for(int i=0;i<2;i++){
            Meter m=data==null?null:data[i];
            bool expired=m!=null&&m.reset.HasValue&&m.reset.Value<=now;
            double? value=m==null||expired?null:m.remaining;
            var bar=C<Border>("Fill"+i);
            Brush color=colors[value<=10?3:value<=20?2:i];
            Text("Pct"+i).Foreground=bar.Background=color;
            Text("Pct"+i).Text=value.HasValue?value.Value.ToString("0.#",inv)+"%":"—";
            bar.Width=((Border)bar.Parent).ActualWidth*value.GetValueOrDefault()/100;
            var time=Text("Time"+i);
            var left=Text("Left"+i);
            left.Text="";
            time.Foreground=colors[4];
            if(m==null){time.Text=busy?"正在读取额度…":"更新失败，稍后自动重试";continue;}
            if(m.minutes>0)Text("Label"+i).Text=m.minutes==10080?"每周":m.minutes%60==0?(m.minutes/60)+" 小时":m.minutes+" 分钟";
            if(!m.reset.HasValue){time.Text=value.HasValue?"重置时间待定":"暂无额度数据";continue;}
            if(expired){time.Text="正在等待额度更新";continue;}
            DateTime local=m.reset.Value.ToLocalTime();
            var day=(local.Date-DateTime.Today).Days;
            time.Text=(day==0?"今天":day==1?"明天":local.ToString("M月d日",inv))+local.ToString(" HH:mm",inv)+" 重置";
            var delta=m.reset.Value-now;
            left.Text=delta.TotalDays>=1?"还剩 "+delta.Days+"天"+delta.Hours+"小时":
                delta.Hours>0?"还剩 "+delta.Hours+"小时"+delta.Minutes+"分":
                delta.Minutes>0?"还剩 "+delta.Minutes+"分钟":"还剩 "+Math.Ceiling(delta.TotalSeconds)+"秒";
            if(failed){left.Text="上次 "+last.ToLocalTime().ToString("HH:mm");left.Foreground=colors[2];}
            else left.Foreground=colors[4];
        }
    }
    async void Refresh(){
        if(busy)return;
        busy=true;
        status.Header="正在更新…";
        Draw();
        try{
            var watching=plan;
            Accept(await Task.Run(delegate{return Query(watching);}));
            failed=false;
            last=DateTime.UtcNow;
            next=last.AddSeconds(60);
            foreach(var m in data)if(m.reset>last&&m.reset<next)next=m.reset.Value.AddSeconds(1);
            status.Header="上次更新  "+last.ToLocalTime().ToString("HH:mm:ss");

        }catch(Exception e){
            failed=true;
            next=DateTime.UtcNow.AddSeconds(60);
            status.Header=e is FileNotFoundException?"未找到 Codex":"更新失败，请检查网络和登录状态";

        }
        busy=false;
        C<Border>("Badge").Background=colors[failed?2:0];
        options.ToolTip="单击设置 · 按住拖动\n"+status.Header;
        CheckPlan();
        Draw();
    }

    static readonly int[] levels={20,35,50,65,80,100};
    void LoadSettings(){
        try{
            var values=File.ReadAllLines(settings);
            int t=int.Parse(values[0],inv);
            if(levels.Contains(t))transparency=t;
            if(values.Length>=3){
                custom=new Point(double.Parse(values[1],inv),double.Parse(values[2],inv));
                anchored=false;
            }
        }catch{}
    }
    void Save(){
        try{
            var lines=new List<string>{transparency.ToString(inv)};
            if(!anchored){lines.Add(custom.X.ToString(inv));lines.Add(custom.Y.ToString(inv));}
            File.WriteAllLines(settings,lines);
        }catch{}
    }
    void Shade(){
        var card=C<Border>("Card");
        byte alpha=(byte)Math.Round(255*(100-transparency)/100.0);
        card.Background=new SolidColorBrush(Color.FromArgb(alpha,11,20,32));
        card.BorderBrush=new SolidColorBrush(Color.FromArgb((byte)(alpha*0.45),255,255,255));
    }
    void AlignButton(){
        var dock=C<Grid>("Dock");
        Point offset=dock.TranslatePoint(new Point(),w);
        handle.Left=w.Left+offset.X;
        handle.Top=w.Top+offset.Y;
    }
    void Position(){
        var transform=PresentationSource.FromVisual(w).CompositionTarget.TransformToDevice;
        var r=Screen.PrimaryScreen.WorkingArea;
        double x=r.Right/transform.M11-w.Width-10;
        double y=r.Bottom/transform.M22-w.Height-10;
        if(!anchored && Screen.AllScreens.Any(a=>
            a.WorkingArea.Contains((int)(custom.X*transform.M11),(int)(custom.Y*transform.M22)) &&
            a.WorkingArea.Contains((int)((custom.X+w.Width-1)*transform.M11),(int)((custom.Y+w.Height-1)*transform.M22)))){
            x=custom.X;y=custom.Y;
        }
        w.Left=x;w.Top=y;
        if(handle!=null)AlignButton();
    }
    void MakeButton(ContextMenu menu){
        // A separate owned HWND keeps the interactive area exactly as small as the button.
        options=new Button{Template=(ControlTemplate)w.Resources["SettingsButton"],Cursor=Cursors.Hand,
                           Focusable=false,ToolTip="单击设置 · 按住拖动",ContextMenu=menu};
        System.Windows.Automation.AutomationProperties.SetName(options,"设置，按住可拖动");
        var dock=C<Grid>("Dock");
        handle=new Window{Owner=w,Content=options,Title="Codex 额度设置",WindowStyle=WindowStyle.None,
                          Width=dock.Width,Height=dock.Height,ResizeMode=ResizeMode.NoResize,
                          Background=Brushes.Transparent,AllowsTransparency=true,
                          ShowInTaskbar=false,ShowActivated=false,Topmost=w.Topmost,UseLayoutRounding=true};
        handle.SourceInitialized+=delegate{StyleWindow(handle,0);};
        handle.Closing+=delegate(object o,System.ComponentModel.CancelEventArgs e){
            if(w.IsVisible){e.Cancel=true;w.Dispatcher.BeginInvoke(new Action(w.Close));}
        };
        AlignButton();
        handle.Show();
        Point down=new Point();
        bool moving=false;
        options.PreviewMouseLeftButtonDown+=delegate(object sender,MouseButtonEventArgs e){
            moving=false;
            down=e.GetPosition(w);
        };
        options.PreviewMouseMove+=delegate(object sender,MouseEventArgs e){
            if(!options.IsMouseCaptured || e.LeftButton!=MouseButtonState.Pressed)return;
            Vector d=e.GetPosition(w)-down;
            if(!moving&&Math.Abs(d.X)<SystemParameters.MinimumHorizontalDragDistance&&
                        Math.Abs(d.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            moving=true;
            var scale=PresentationSource.FromVisual(w).CompositionTarget.TransformToDevice;
            var screen=Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
            double x=Math.Max(screen.Left/scale.M11,Math.Min(w.Left+d.X,screen.Right/scale.M11-w.Width));
            double y=Math.Max(screen.Top/scale.M22,Math.Min(w.Top+d.Y,screen.Bottom/scale.M22-w.Height));
            custom=new Point(x,y);anchored=false;
            w.Left=x;w.Top=y;AlignButton();
        };
        options.LostMouseCapture+=delegate{if(moving)Save();};
        options.Click+=delegate{
            if(moving)return;
            menu.PlacementTarget=options;
            menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Top;
            menu.IsOpen=true;
        };
    }
    static void Auto(bool on){
        if(!on){File.Delete(startup);return;}
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link=shell.CreateShortcut(startup);
        link.TargetPath=exe;
        link.WorkingDirectory=dir;
        link.Description="显示 Codex 剩余额度和重置时间";
        link.IconLocation=exe+",0";
        link.Save();
    }

    static EventWaitHandle openSignal;
    void Run(EventWaitHandle show){
        var app=new Application{ShutdownMode=ShutdownMode.OnMainWindowClose};
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("panel.xaml"))
            w=(Window)XamlReader.Load(stream);
        LoadSettings();Shade();
        var menu=new ContextMenu{FontFamily=new FontFamily("Microsoft YaHei UI"),FontSize=13};
        status=new MenuItem{IsEnabled=false,Header="正在读取"};
        menu.Items.Add(status);
        menu.Items.Add(new Separator());
        InitSchedule(menu);
        var reload=new MenuItem{Header="立即更新"};
        reload.Click+=delegate{Refresh();};menu.Items.Add(reload);
        var opacity=new MenuItem{Header="背景透明度"};
        foreach(int t in levels){
            var choice=new MenuItem{Header=t==100?"100% · 全透明":t+"%",IsCheckable=true,IsChecked=t==transparency};
            choice.Click+=delegate{
                transparency=t;Shade();Save();
                foreach(MenuItem item in opacity.Items)item.IsChecked=item==choice;
            };
            opacity.Items.Add(choice);
        }
        menu.Items.Add(opacity);
        var pin=new MenuItem{Header="始终置顶",IsCheckable=true,IsChecked=true};
        pin.Click+=delegate{w.Topmost=handle.Topmost=pin.IsChecked;};menu.Items.Add(pin);
        var auto=new MenuItem{Header="登录时自动启动",IsCheckable=true,IsChecked=File.Exists(startup)};
        auto.Click+=delegate{try{Auto(auto.IsChecked);}catch{auto.IsChecked=File.Exists(startup);MessageBox.Show("无法更改登录启动项。");}};menu.Items.Add(auto);
        var move=new MenuItem{Header="移回主屏右下角"};
        move.Click+=delegate{anchored=true;Position();Save();};menu.Items.Add(move);
        menu.Items.Add(new Separator());
        var quit=new MenuItem{Header="退出小窗"};
        quit.Click+=delegate{w.Close();};menu.Items.Add(quit);
        w.SourceInitialized+=delegate{
            // WPF provides WS_EX_LAYERED via AllowsTransparency. Let Windows skip the whole card for input.
            StyleWindow(w,WS_EX_TRANSPARENT|WS_EX_NOACTIVATE);
            Position();
        };
        w.Closing+=delegate(object sender,System.ComponentModel.CancelEventArgs e){
            if(checking&&plan!=null&&(plan.Phase=="running"||plan.Phase=="sending"||plan.Phase=="queued")){
                if(MessageBox.Show("正在向原会话交接或执行任务，退出可能中断任务。仍然退出？","任务恢复",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)e.Cancel=true;
            }
        };
        clock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        clock.Tick+=delegate{
            if(openSignal.WaitOne(0))OpenEditor();
            if(show.WaitOne(0)){
                Position();w.Topmost=false;pin.IsChecked=w.Topmost=handle.Topmost=true;Refresh();
            }
            ScheduleTick();
            if(!busy && (DateTime.UtcNow>=next || next>DateTime.UtcNow.AddMinutes(2)))Refresh();
            else Draw();
        };
        SystemEvents.DisplaySettingsChanged+=delegate{w.Dispatcher.BeginInvoke(new Action(Position));};
        SystemParameters.StaticPropertyChanged+=delegate(object o,System.ComponentModel.PropertyChangedEventArgs e){
            if(e.PropertyName=="WorkArea")w.Dispatcher.BeginInvoke(new Action(Position));
        };
        w.Loaded+=delegate{MakeButton(menu);clock.Start();Refresh();if(Environment.GetCommandLineArgs().Contains("--resume"))OpenEditor();};
        app.Run(w);
    }
    [STAThread]static void Main(){
        bool first;
        using(var signal=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\CodexQuota_Desktop_41CE3",out first)){
            using(openSignal=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\CodexQuota_Plan_41CE3")){
            if(!first){if(Environment.GetCommandLineArgs().Contains("--resume"))openSignal.Set();else signal.Set();return;}
            try{new Quota().Run(signal);}catch(Exception e){File.WriteAllText(Path.Combine(dir,"error.log"),e.ToString());}
            }
        }
    }
}
