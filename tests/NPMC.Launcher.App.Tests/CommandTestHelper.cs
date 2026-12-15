using NPMC.Launcher.App.ViewModels;
using Xunit;
using System.Windows.Input;

namespace NPMC.Launcher.App.Tests;

internal static class CommandTestHelper
{
    internal static async Task ClickAsync(ICommand command, ICommand? ready = null)
    {
        Assert.True(command.CanExecute(null));
        // 后台刷新也会触发 CanExecuteChanged，只有本次执行的任务能确定完成时机。
        var asyncCommand = Assert.IsType<AsyncRelayCommand>(command);
        await asyncCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((ready ?? command).CanExecute(null));
    }
}
