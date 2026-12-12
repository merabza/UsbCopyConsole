namespace UsbCopyConsole.Tests;

//Test classes that redirect the process-wide console output or change process-wide input switches
//(Inputer.AnswerYesToAll) share this collection, so they run one after another
[CollectionDefinition(Name)]
public sealed class ConsoleCaptureCollection
{
    public const string Name = "Console capture";
}
