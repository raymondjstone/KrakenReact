namespace KrakenReact.Server.Services;

public static class CronSchedules
{
    /// <summary>
    /// A cron for "every <paramref name="minutes"/> minutes", offset by <paramref name="offsetMinute"/> past the hour.
    /// Under an hour, the run minutes are listed within each hour. An hour or more becomes every N hours, because the cron
    /// minute field only runs 0-59: "*/240" or a minute list was at best hourly, never the interval asked for.
    /// </summary>
    public static string EveryMinutes(int minutes, int offsetMinute = 0)
    {
        minutes = Math.Max(1, minutes);
        offsetMinute = Math.Clamp(offsetMinute, 0, 59);
        if (minutes < 60)
        {
            var runs = new List<int>();
            for (var m = offsetMinute % minutes; m < 60; m += minutes) runs.Add(m);
            return $"{string.Join(",", runs)} * * * *";
        }
        var hours = Math.Clamp(minutes / 60, 1, 23);
        return hours == 1 ? $"{offsetMinute} * * * *" : $"{offsetMinute} */{hours} * * *";
    }
}
