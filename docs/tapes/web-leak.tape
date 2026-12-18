# Run from the repository root after `dotnet build -c Release`. Starts the leaking TuningWeb sample and its load.
Output docs/images/web-leak.gif
Set Shell bash
Set FontSize 15
Set Width 1520
Set Height 760
Set Padding 16
Set Theme "Dracula"
Set TypingSpeed 40ms
Hide
Type "(cd samples/TuningWeb && ASPNETCORE_URLS=http://127.0.0.1:5300 setsid dotnet run -c Release --no-build --no-launch-profile >/dev/null 2>&1 < /dev/null &) ; sleep 5; setsid docs/tapes/load-tuning.sh 60 >/dev/null 2>&1 < /dev/null & disown; sleep 3; export PS1='\[\e[32m\]~\[\e[0m\] $ ' && clear"
Enter
Sleep 9s
Show
Type "curl -s localhost:5300/stats; sleep 5; echo; curl -s localhost:5300/stats; echo"
Enter
Sleep 7s
Type "go tool pprof 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'"
Enter
Sleep 16s
Type "top 4"
Enter
Sleep 3s
Type "peek Reports.Get"
Enter
Sleep 5s
Type "quit"
Enter
Sleep 1s
