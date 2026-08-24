/// <summary>
/// Registers operational schedules after channel validation succeeds.
/// </summary>
public static class StartupScheduleRegistration
{
    /// <summary>
    /// Clears and registers the standard operational schedule set.
    /// </summary>
    public static void RegisterOperationalSchedules()
    {
        Scheduler.Clear();
        Scheduler.AddItem(new ScheduleItem("ServerRestart",
            Localization.Get("sch_name_serverrestart"),
            Application.BotSettings.ServerScheduleSettings.GetServerRestartSchedule(),
            Schedules.ServerRestart,
            null));
        Scheduler.AddItem(new ScheduleItem("ServerRestartAnnouncer",
            Localization.Get("sch_name_serverrestartannouncer"),
            System.Convert.ToUInt64(System.TimeSpan.FromSeconds(30).TotalMilliseconds),
            Schedules.ServerRestartAnnouncer,
            null));
        Scheduler.AddItem(new ScheduleItem("WorkshopItemUpdateChecker",
            Localization.Get("sch_name_workshopitemupdatechecker"),
            Application.BotSettings.ServerScheduleSettings.WorkshopItemUpdateSchedule,
            Schedules.WorkshopItemUpdateChecker,
            null));
        Scheduler.AddItem(new ScheduleItem("AutoServerStart",
            Localization.Get("sch_name_autoserverstarter"),
            System.Convert.ToUInt64(System.TimeSpan.FromSeconds(30).TotalMilliseconds),
            Schedules.AutoServerStart,
            null));
        Scheduler.AddItem(new ScheduleItem("BotVersionChecker",
            Localization.Get("sch_name_botnewversioncchecker"),
            System.Convert.ToUInt64(System.TimeSpan.FromMinutes(5).TotalMilliseconds),
            Schedules.BotVersionChecker,
            null));
        Localization.AddSchedule();
    }
}
