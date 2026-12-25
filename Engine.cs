using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;

class Frame : Dictionary<string,double> {
    public static readonly string[] Wheels = {"FrontLeft","FrontRight","RearLeft","RearRight"};
    public static Frame Parse(byte[] b) {
        if (b.Length != 311 && b.Length != 324) return null;
        int shift = b.Length == 324 ? 12 : 0;
        var f = new Frame();
        f["IsRaceOn"] = BitConverter.ToInt32(b,0) > 0 ? 1 : 0;
        f["TimestampMS"] = BitConverter.ToUInt32(b,4);
        f["CurrentEngineRpm"] = BitConverter.ToSingle(b,16);
        f["Speed"] = BitConverter.ToSingle(b,244+shift);
        double minSlip=double.PositiveInfinity, maxAbsSlip=0;
        for (int i=0;i<4;i++) {
            double slip=BitConverter.ToSingle(b,84+4*i);
            f["TireSlipRatio"+Wheels[i]]=slip;
            minSlip=Math.Min(minSlip,slip);
            maxAbsSlip=Math.Max(maxAbsSlip,Math.Abs(slip));
        }
        f["MinSlip"]=minSlip;
        f["MaxAbsSlip"]=maxAbsSlip;
        string[] inputs = {"Accelerator","Brake","Clutch","Handbrake","Gear"};
        for (int i=0;i<inputs.Length;i++) f[inputs[i]] = b[303+shift+i];
        return f.Values.Any(x=>double.IsNaN(x)||double.IsInfinity(x)) ? null : f;
    }
}

class Filter {
    public string key {get;set;}
    public string op {get;set;}
    public bool changed {get;set;}
    public string value {get;set;}
    double target;
    public void Validate(Frame schema) {
        if (key == null || !schema.ContainsKey(key)) throw new Exception("未知字段 "+key);
        if (changed) return;
        if (!new[]{">","<",">=","<=","=","==","!="}.Contains(op) ||
            !double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out target) ||
            double.IsInfinity(target)||double.IsNaN(target)) throw new Exception("条件错误 "+key);
    }
    public bool Match(Frame f, Frame last) {
        double v=f[key];
        if (changed) return last!=null && last[key]!=v;
        switch(op) {
            case ">":return v>target;
            case "<":return v<target;
            case ">=":return v>=target;
            case "<=":return v<=target;
            case "!=":return v!=target;
            default:return v==target;
        }
    }
}
class Effect {
    public string side {get;set;}
    public int? mode {get;set;}
    public int[] @params {get;set;}
    public static readonly Effect Idle = new Effect{mode=0,@params=new[]{0,1,0,0}};
    public bool Valid() {
        return mode.HasValue && mode>=0 && mode<=255 && @params!=null &&
               @params.Length==4 && @params.All(x=>x>=0 && x<=255);
    }
    public int[] Values(int channel) {
        return new[]{0,channel,19,mode.Value}.Concat(@params).ToArray();
    }
}
class Rule {
    public string name {get;set;}
    public string condition {get;set;}
    public Filter[] filters {get;set;}
    public Effect trigger {get;set;}
    public int priority {get;set;}
    public double duration {get;set;}
    public long Until;
    public bool WasTrue;
    public bool Matches(Frame now, Frame prev) {
        return condition=="and" ? filters.All(x=>x.Match(now,prev)) : filters.Any(x=>x.Match(now,prev));
    }
}
class Engine {
    public Dictionary<string,Effect> defaults {get;set;}
    public Rule[] actions {get;set;}
    public Rule Left, Right;
    Frame current;
    public static Engine Load(string text) {
        var e = new JavaScriptSerializer().Deserialize<Engine>(text);
        if(e==null || e.actions==null || e.actions.Length==0) throw new Exception("缺少 actions");
        if(e.defaults==null) e.defaults=new Dictionary<string,Effect>();
        foreach(var pair in e.defaults) {
            if((pair.Key!="left" && pair.Key!="right") || pair.Value==null || !pair.Value.Valid())
                throw new Exception("默认效果错误 defaults."+pair.Key);
        }
        var schema=Frame.Parse(new byte[324]);
        foreach(var r in e.actions) {
            var t=r.trigger;
            if(string.IsNullOrWhiteSpace(r.name) || t==null || (t.side!="left" && t.side!="right")
                || !t.Valid() || (r.condition!="and" && r.condition!="or")
                || r.filters==null || r.filters.Length==0 || r.duration<0 || r.duration>3600
                || double.IsNaN(r.duration)) throw new Exception("规则错误 "+r.name);
            foreach(var f in r.filters) f.Validate(schema);
        }
        e.actions=e.actions.OrderByDescending(r=>r.priority).ToArray();
        e.Reset();
        return e;
    }
    public void Reset() {
        current=null;
        Left=Right=null;
        foreach(var r in actions){r.Until=0; r.WasTrue=false;}
    }
    // Timed rules latch on an edge. A timer tick must never replay a gear change.
    public void Update(Frame next,long ms) {
        if(next==null && current==null) return;
        var f=next??current;
        Left=Right=null;
        foreach(var r in actions) {
            bool match=r.Matches(f,current);
            if(r.duration>0) {
                if(next!=null) {
                    if(match && (!r.WasTrue || r.filters.Any(x=>x.changed)))
                        r.Until=ms+(long)Math.Ceiling(r.duration*1000);
                    r.WasTrue=match;
                }
                match=ms<r.Until;
            }
            if(!match) continue;
            if(r.trigger.side=="left") {if(Left==null) Left=r;}
            else if(Right==null) Right=r;
        }
        current=f;
    }
    public long Deadline() {
        long due=long.MaxValue;
        if(Left!=null && Left.duration>0) due=Left.Until;
        if(Right!=null && Right.duration>0) due=Math.Min(due,Right.Until);
        return due;
    }
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer();
    public Effect Output(int side) {
        if(current==null) return Effect.Idle;
        Rule rule=side==1?Left:Right;
        if(rule!=null) return rule.trigger;
        Effect fallback;
        return defaults.TryGetValue(side==1?"left":"right",out fallback) ? fallback : Effect.Idle;
    }
    object Instruction(int side) {
        return new {type=1, parameters=Output(side).Values(side)};
    }
    public string Packet(bool reverse=false) {
        var empty=new {type=0,parameters=(int[])null};
        return Json.Serialize(new {instructions=new object[]{Instruction(reverse?2:1),Instruction(reverse?1:2),empty,empty}});
    }
}
