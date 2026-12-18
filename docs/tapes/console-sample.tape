Output docs/images/console-sample.gif
Set Shell bash
Set FontSize 15
Set Width 1520
Set Height 720
Set Padding 16
Set Theme "Dracula"
Set TypingSpeed 45ms
Hide
Type "cd samples/ConsoleSample && rm -rf out && export PS1='\[\e[32m\]ConsoleSample\[\e[0m\] $ ' && clear"
Enter
Sleep 500ms
Show
Type "dotnet run -c Release"
Enter
Sleep 8s
Type "ls out/"
Enter
Sleep 1500ms
Type "go tool pprof -top -nodecount=8 out/cpu.pb.gz"
Enter
Sleep 6s
