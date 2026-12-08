# WpfObservableUnusedEvent

This scenario reproduces a CS0067 warning ("The event 'ViewModel.PropertyChanged' is never used") that is reported
for the temporary assembly that WPF compiles during `MarkupCompilePass1` (the `_wpftmp` project).

The `[Observable]` aspect introduces a field-like `PropertyChanged` event and raises it only from the body of the
introduced `OnPropertyChanged` method. In the `WpfPrecompile` compilation scenario, Metalama adds the design-time
stubs of the introduced members to the temporary compilation. These stubs have no meaningful bodies, so nothing in
the temporary compilation raises the event, and the compiler reports CS0067. The final compilation is correct.

`MainWindow.xaml` references `ViewModel` so that the build creates the temporary project.
`test.json` forbids CS0067.
