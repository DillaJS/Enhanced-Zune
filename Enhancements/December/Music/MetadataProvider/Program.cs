namespace EnhancedZune.AlbumInfo.Worker;
internal static class Program
{
 static async Task<int> Main(string[] args){if(args.Length!=2||args[0]!="serve"){Console.Error.WriteLine("Supply serve and an owned cache directory.");return 2;}ImageRuntime.Register();await RuntimeProtocol.Run(args[1]);return 0;}
}

