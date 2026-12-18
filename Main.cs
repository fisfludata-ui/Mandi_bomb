// Entry point for the online server (Render runs it in Docker). start.bat does not use this file.
using System;
using System.IO;

public static class Program
{
    public static void Main()
    {
        int port;
        if (!int.TryParse(Environment.GetEnvironmentVariable("PORT"), out port)) port = 10000;
        GameServer.RunOnline(AppContext.BaseDirectory, port);
    }
}
