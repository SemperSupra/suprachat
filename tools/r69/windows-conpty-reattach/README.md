# R69 Windows ConPTY reattachment fixture

The supervisor owns a single Windows pseudoconsole and a fixed fixture child. Two
sequential client processes connect through a current-user named pipe. The first
exits before the second starts. Each client sends one fixed key, and the supervisor
checks the same child PID and strictly increasing sequence in the ConPTY output.
The first client verifies wrong-attempt and unattached-input refusal. Both verify
duplicate attach refusal. The supervisor sends the fixed exit key and waits for
the child exit code and both ConPTY pipe workers. The fixture uses no shell
commands, accounts, saved sessions, or user input.

Build with the .NET 10 SDK using `dotnet build WindowsConPtyReattach.csproj`.
For an admitted disposable Windows environment, run the built
`WindowsConPtyReattach.exe` directly (the apphost also starts the child and clients).
Exit 0 means the fixture passed, 1 means it failed, and 77 means the Windows
version lacks ConPTY support.

`WindowsInteractiveTerminal.cs` is copied from the frozen R59 prototype at
`1fa6bd90c3a2a876f4f487a0323ff65aa3803258`. Its owner holds the pseudoconsole,
drains output while the child runs, closes the console, and joins both pipe
workers. The fixture holds that owner across the two client lifetimes. The
supervisor must stay alive throughout. This scope covers local synthetic
reattachment and leaves product integration and owner HIL outside the fixture.

The supervisor starts the fixture child suspended and attaches it to its own
Windows Job Object before resuming execution. The qualification checks empty
scope readback after normal reattachment and exit, and after Stop in a second
disposable session.
