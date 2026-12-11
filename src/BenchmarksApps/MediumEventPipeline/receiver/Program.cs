using MediumReceiver;

var app = ReceiverHost.Create(args);
app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine("Medium receiver ready."));
await app.RunAsync();
