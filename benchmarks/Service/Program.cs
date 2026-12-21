// What profiling costs a web API while it serves traffic (benchmarks/README.md):
//
//   Service server [--port 5099] [--idle-threads 0]       the web API, with MapPprof
//   Service load --server <Service.dll | AOT executable>   the driver: starts a server per scenario and measures it
//                [--runs 3] [--seconds 10] [--rate auto|N] [--clients 32] [--idle-threads 200] [--scenario cpu,wall] [--no-pin] [--save <dir>]
//                [--scenario no-pprof,...]                  also the server without MapPprof (what the endpoints cost while nobody profiles)
//   Service load --soak --server <...> [--scenario cpu,wall] [--seconds 10,30,60,120] [--repeat 1] [--rate 2000]
//                                                          long and repeated recordings: stop time, peak and remaining memory, threads, fds
return args.FirstOrDefault() switch
{
    "server" => RunServer(args),
    "load" => await Service.Load.RunAsync(args),
    _ => Usage(),
};

static int RunServer(string[] args)
{
    Service.Server.Run(args);
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("usage: Service server [--port N] [--idle-threads N] | Service load --server <Service.dll | executable> [options]");
    return 2;
}
