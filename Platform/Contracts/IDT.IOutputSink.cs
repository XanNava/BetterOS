namespace Alexander.Contracts;

// Where a Core instance sends its output when the host isn't a console.
// Alexander.Gui passes one to CoreEntryPoint.CreateWithOutput; it may be
// called from any thread (background services write to it too).
public interface IOutputSink {
	void WriteLine(string text, bool isError);
}

// A sink that can also show a group: a heading line shown like a command
// (the GUI's command window folds what's under it), then its lines - e.g.
// a worker run's output (the "terminal.group" call). A host that can't
// just doesn't implement it; Core then writes plain lines.
public interface IGroupOutputSink {
	void WriteGroup(string heading, IReadOnlyList<string> lines);
}
