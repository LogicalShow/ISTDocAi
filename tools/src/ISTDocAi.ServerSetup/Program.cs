using ISTDocAi.Provisioning;
return await ConsoleLifetime.Run(args, false, new ProvisionConsole(), new AzureServerEnvironment());
