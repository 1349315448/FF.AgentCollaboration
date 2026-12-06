using System.Globalization;

namespace FF.AgentCollaboration.Domain;

internal sealed class ScheduleCron
{
    private static readonly string[] Months=["JAN","FEB","MAR","APR","MAY","JUN","JUL","AUG","SEP","OCT","NOV","DEC"];
    private static readonly string[] Weekdays=["SUN","MON","TUE","WED","THU","FRI","SAT"];
    private readonly int[] minutes,hours,days,months,weekdays;
    private readonly bool everyDay,everyWeekday;

    private ScheduleCron(string[] fields)
    {
        minutes=Field(fields[0],0,59);
        hours=Field(fields[1],0,23);
        days=Field(fields[2],1,31);
        months=Field(fields[3],1,12,Months);
        weekdays=Field(fields[4],0,7,Weekdays).Select(day=>day%7).Distinct().ToArray();
        everyDay=fields[2].StartsWith('*');
        everyWeekday=fields[4].StartsWith('*');
    }

    internal static ScheduleCron Parse(string expression)
    {
        var fields=expression.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        return expression.Length<=120 && fields.Length==5 ? new(fields) : throw Invalid();
    }

    internal long? Next(long after,TimeZoneInfo zone)
    {
        var start=ScheduleRule.Local(after,zone).Date;
        var end=start.AddYears(8);
        for (var day=start;day<end;day=day.AddDays(1))
        {
            if (!months.Contains(day.Month)) continue;
            bool dayMatches=days.Contains(day.Day), weekdayMatches=weekdays.Contains((int)day.DayOfWeek);
            if (!(everyDay || everyWeekday ? dayMatches && weekdayMatches : dayMatches || weekdayMatches)) continue;
            long? earliest=null;
            foreach (int hour in hours)
                foreach (int minute in minutes)
                    foreach (long candidate in ScheduleRule.Instants(day.AddHours(hour).AddMinutes(minute),zone))
                        if (candidate>after && (earliest==null || candidate<earliest)) earliest=candidate;
            if (earliest!=null) return earliest;
        }
        return null;
    }

    private static int[] Field(string text,int min,int max,string[]? names=null)
    {
        int Value(string raw)
        {
            int index=names==null ? -1 : Array.IndexOf(names,raw.ToUpperInvariant());
            if (index>=0) return index+min;
            return int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out int value) && value>=min && value<=max
                ? value : throw Invalid();
        }

        var values=new SortedSet<int>();
        foreach (string part in text.Split(','))
        {
            string[] stepped=part.Split('/');
            int step=1;
            if (stepped.Length>2 || stepped.Length==2 &&
                (!int.TryParse(stepped[1],NumberStyles.None,CultureInfo.InvariantCulture,out step) || step<1 || step>max-min+1))
                throw Invalid();
            string[] range=stepped[0].Split('-');
            int first=range[0]=="*" ? min : Value(range[0]);
            int last=range.Length==2 ? Value(range[1]) : range[0]=="*" || stepped.Length==2 ? max : first;
            if (range.Length>2 || first>last || range.Length==2 && range[0]=="*") throw Invalid();
            for (int value=first;value<=last;value+=step) values.Add(value);
        }
        return [..values];
    }

    private static WorkbenchError Invalid() => new("请填写有效的五段 Cron（分、时、日、月、星期）");
}
