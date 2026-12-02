using System;
using System.IO;
using Castle.Facilities.Logging;
using DotNetEnv;
using Abp;
using Abp.Collections.Extensions;
using Abp.Dependency;
using Castle.Services.Logging.SerilogIntegration;
using Serilog;
using Serilog.Formatting.Compact;
using SerilogLog = Serilog.Log;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using AqualLifeStyle.EntityFrameworkCore;
using AqualLifeStyle.Configuration;

namespace AqualLifeStyle.Migrator
{
    public class Program
    {
        private static bool _quietMode;

        public static int Main(string[] args)
        {
            LoadEnvFile();
            ParseArgs(args);
            var isProduction = string.Equals(
                Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
                "Production",
                StringComparison.OrdinalIgnoreCase);
            var loggerConfiguration = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Application", "AqualLifeStyle.Migrator");
            SerilogLog.Logger = isProduction
                ? loggerConfiguration.WriteTo.Console(new RenderedCompactJsonFormatter()).CreateLogger()
                : loggerConfiguration.WriteTo.Console().CreateLogger();
            try
            {
                if (Array.Exists(args, argument => string.Equals(
                        argument,
                        AqGreenM58M60SqlMigration.CommandLineArgument,
                        StringComparison.Ordinal)))
                {
                    if (args.Length != 1)
                    {
                        throw new ArgumentException("The AQGreen M58-M60 SQL command does not accept additional arguments.");
                    }

                    return RunAqGreenM58M60Sql();
                }

                using (var bootstrapper = AbpBootstrapper.Create<AqualLifeStyleMigratorModule>())
                {
                    AqualLifeStyle.Configuration.ApplicationRecoveryMode.DenyBusinessOperation(
                        AqualLifeStyle.Configuration.AppConfigurations.Get(AppContext.BaseDirectory));
                    bootstrapper.IocManager.IocContainer
                        .AddFacility<LoggingFacility>(f => f.LogUsing<SerilogFactory>());

                    bootstrapper.Initialize();

                    using (var migrateExecuter = bootstrapper.IocManager.ResolveAsDisposable<MultiTenantMigrateExecuter>())
                    {
                        var migrationSucceeded = migrateExecuter.Object.Run(_quietMode);
                        if (!_quietMode)
                        {
                            Console.WriteLine("Press ENTER to exit...");
                            Console.ReadLine();
                        }
                        return migrationSucceeded ? 0 : 1;
                    }
                }
            }
            catch (Exception exception)
            {
                SerilogLog.Fatal(exception, "Database migration failed unexpectedly");
                return 1;
            }
            finally
            {
                SerilogLog.CloseAndFlush();
            }
        }

        private static int RunAqGreenM58M60Sql()
        {
            var configuration = AppConfigurations.Get(AppContext.BaseDirectory);
            var connectionString = configuration[$"ConnectionStrings:{AqualLifeStyleConsts.ConnectionStringName}"];
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("The configured PostgreSQL connection string is required.");
            }

            var options = new DbContextOptionsBuilder<AqualLifeStyleDbContext>();
            AqualLifeStyleDbContextConfigurer.Configure(options, connectionString);
            using (var context = new AqualLifeStyleDbContext(options.Options))
            {
                AqGreenM58M60SqlMigration.RunAsync(
                    context,
                    Environment.GetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedHostEnvironmentVariable),
                    Environment.GetEnvironmentVariable(AqGreenM58M60SqlMigration.ExpectedDatabaseEnvironmentVariable))
                    .GetAwaiter()
                    .GetResult();
            }

            return 0;
        }

        private static void LoadEnvFile()
        {
            if (!string.Equals(
                    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
                    "Development",
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var directory = Directory.GetCurrentDirectory();
            while (!string.IsNullOrEmpty(directory))
            {
                var envPath = Path.Combine(directory, ".env");
                if (File.Exists(envPath))
                {
                    Env.Load(envPath);
                    return;
                }

                directory = Directory.GetParent(directory)?.FullName;
            }
        }

        private static void ParseArgs(string[] args)
        {
            if (args.IsNullOrEmpty())
            {
                return;
            }

            foreach (var arg in args)
            {
                switch (arg)
                {
                    case "-q":
                        _quietMode = true;
                        break;
                }
            }
        }
    }
}
