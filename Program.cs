using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class Program {
    static volatile bool quit;
    static readonly Stopwatch clock=Stopwatch.StartNew();
    static readonly string rules=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"rules.json");
    static string loaded, error="";
    static Engine engine;
    static bool live, sent;
    static volatile bool toggle;
    static bool suspended;
    static int retries;
    static Frame frame;
    static string status="等待遥测", lastPacket;
    static long lastFrame, lastSend;
    static int badLength;
    static void Reload() {
        try {
            string text=File.ReadAllText(rules,Encoding.UTF8);
            if(text!=loaded) {
                var replacement=Engine.Load(text);
                if(live) replacement.Update(frame,clock.ElapsedMilliseconds);
                engine=replacement;
                loaded=text;
            }
            error="";
        } catch(Exception ex) {
            if(engine==null) throw;
            error="沿用上一版配置 | "+ex.Message.Split('\n')[0];
        }
    }
    static void Send(UdpClient udp,IPEndPoint dest,long now,bool force,bool reverse=false) {
        string packet=engine.Packet(reverse);
        if(!force && packet==lastPacket && now-lastSend<200) return;
        byte[] b=Encoding.ASCII.GetBytes(packet);
        udp.Send(b,b.Length,dest);
        lastPacket=packet; lastSend=now; sent=true;
    }
    static void Idle(string why,UdpClient udp,IPEndPoint dest,bool force=false) {
        status=why;
        if(!live && !force) return;
        live=false;
        frame=null;
        engine.Reset();
        retries=2;
        Send(udp,dest,clock.ElapsedMilliseconds,true);
    }
    static string Label(Rule r,int side) {
        var t=engine.Output(side);
        return (r==null?(live?"默认":"复位"):r.name)+"   mode "+t.mode+" ["+string.Join(",",t.@params)+"]";
    }
    static void Show(int hz,int input,int output) {
        string[] lines={
            string.Format("Forza Independent   UDP {0} -> {1}   R 复位/恢复   Q 退出",input,output),
            string.Format("{0}   {1} Hz   {2} 条规则   {3}",status,hz,engine.actions.Length,
                badLength==0?"":"最近忽略的包长 "+badLength),
            !live?"":string.Format("{0:F1} km/h   档位 {1}   油门 {2:P0}   刹车 {3:P0}   {4:F0} RPM",
                frame["Speed"]*3.6,frame["Gear"],frame["Accelerator"]/255,frame["Brake"]/255,frame["CurrentEngineRpm"]),
            !live?"":string.Format("滑移率  左前 {0:F2}  右前 {1:F2}  左后 {2:F2}  右后 {3:F2}",
                frame["TireSlipRatioFrontLeft"],frame["TireSlipRatioFrontRight"],frame["TireSlipRatioRearLeft"],frame["TireSlipRatioRearRight"]),
            "LT   "+Label(engine.Left,1),"RT   "+Label(engine.Right,2),error
        };
        if(Console.IsOutputRedirected) { Console.WriteLine(string.Join(" | ",lines));return; }
        try {
            int width=Console.WindowWidth-1;
            if(width<10 || Console.WindowHeight<lines.Length+1) return;
            for(int i=0;i<lines.Length;i++) {
                Console.SetCursorPosition(0,i);
                var line=new StringBuilder();
                int size=0;
                foreach(char c in lines[i]) {
                    int w=c<128?1:2;
                    if(size+w>width)break;
                    size+=w; line.Append(char.IsControl(c)?' ':c);
                }
                Console.Write(line.ToString()+new string(' ',width-size));
            }
        } catch(ArgumentOutOfRangeException) {} catch(IOException) {}
    }
    static void Run(int input,int output) {
        Reload();
        var dest=new IPEndPoint(IPAddress.Loopback,output);
        using(var rx=new UdpClient())
        using(var tx=new UdpClient()) {
            rx.ExclusiveAddressUse=true;
            rx.Client.Bind(new IPEndPoint(IPAddress.Loopback,input));
            var from=new IPEndPoint(IPAddress.Any,0);
            long reload=0,display=0,sample=0;
            double lastStamp=-1;
            int count=0,hz=0;
            if(Console.IsInputRedirected) {
                var reader=new Thread(delegate() {
                    int c;
                    while((c=Console.Read())!=-1) {
                        if(c=='q'||c=='Q') {quit=true;break;}
                        if(c=='r'||c=='R') toggle=true;
                    }
                });
                reader.IsBackground=true;
                reader.Start();
            }
            if(!Console.IsOutputRedirected) Console.Clear();
            try {
                while(!quit) {
                    if(!Console.IsInputRedirected && Console.KeyAvailable) {
                        var key=Console.ReadKey(true).Key;
                        if(key==ConsoleKey.Q) break;
                        if(key==ConsoleKey.R) toggle=true;
                    }
                    if(toggle) {
                        toggle=false;
                        suspended=!suspended;
                        lastStamp=-1;
                        Idle(suspended?"已手动复位，按 R 恢复":"等待遥测",tx,dest,true);
                    }
                    Frame next=null;
                    if(rx.Client.Poll(5000,SelectMode.SelectRead)) {
                        byte[] bytes=rx.Receive(ref from);
                        next=Frame.Parse(bytes);
                        if(next==null) badLength=bytes.Length;
                    }
                    long now=clock.ElapsedMilliseconds;
                    bool refresh=now>=reload;
                    if(refresh) { Reload(); reload=now+500; }
                    if(live && now-lastFrame>=500) Idle("断流或时间戳停滞",tx,dest);
                    if(next!=null && !suspended) {
                        count++;
                        if(next["IsRaceOn"]==0) {
                            lastStamp=-1;
                            Idle("游戏暂停或未驾驶",tx,dest,!sent);
                        }
                        else if(lastStamp!=next["TimestampMS"]) {
                            lastStamp=next["TimestampMS"];
                            retries=0;
                            live=true; status="驾驶中"; frame=next; lastFrame=now;
                            engine.Update(frame,now);
                        }
                    }
                    if(live) {
                        bool expired=now>=engine.Deadline();
                        if(expired) engine.Update(null,now);
                        if(next!=null || expired || refresh || now-lastSend>=200)
                            Send(tx,dest,now,false);
                    }
                    // The station deduplicates identical packets. Keep side IDs but swap order on retry.
                    if(!live && retries>0 && now-lastSend>=150) {
                        Send(tx,dest,now,true,retries==2);
                        retries--;
                    }
                    if(now-sample>=1000) {hz=(int)(count*1000L/(now-sample)); count=0;sample=now;}
                    if(now>=display) {Show(hz,input,output); display=now+200;}
                }
            } finally {
                if(sent) {
                    engine.Reset();
                    for(int i=0;i<3;i++) {
                        Send(tx,dest,clock.ElapsedMilliseconds,true,i==1);
                        if(i<2) Thread.Sleep(150);
                    }
                }
                Console.WriteLine();
            }
        }
    }
    static int Main(string[] args) {
        Console.OutputEncoding=new UTF8Encoding(false);
        Console.CancelKeyPress+=(s,e)=>{e.Cancel=true; quit=true;};
        try {
            int input=args.Length>0?int.Parse(args[0]):5301;
            int output=args.Length>1?int.Parse(args[1]):7878;
            if(input==output || input<1 || output<1 || args.Length>2) throw new Exception("参数应为两个不同的端口号");
            Run(input,output);
            return 0;
        } catch(Exception e) {Console.Error.WriteLine("启动或运行失败 | "+e.Message);return 1;}
    }
}
