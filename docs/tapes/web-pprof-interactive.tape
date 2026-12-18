Output docs/images/web-pprof-interactive.gif
Set Shell bash
Set FontSize 15
Set Width 1520
Set Height 760
Set Padding 16
Set Theme "Dracula"
Set TypingSpeed 40ms
Hide
Type "setsid docs/tapes/load.sh 60 >/dev/null 2>&1 < /dev/null & disown; export PS1='\[\e[32m\]~\[\e[0m\] $ ' && clear"
Enter
Sleep 500ms
Show
Type "go tool pprof 'http://127.0.0.1:5199/debug/pprof/profile?seconds=5'"
Enter
Sleep 9s
Type "top 6"
Enter
Sleep 3s
Type "peek HashLoop"
Enter
Sleep 4s
Type "quit"
Enter
Sleep 1s
