using FluentAssertions;
using OmenCore.Linux.Hardware;

namespace OmenCore.Linux.Tests.Hardware;

/// <summary>GitHub #284: the omen-rgb-keyboard driver takes the mode as a word and the speed as 1-10.</summary>
public sealed class LinuxKeyboardAnimationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("omencore-rgb-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SetAnimation_WritesModeAndClampedSpeed()
    {
        File.WriteAllText(Path.Combine(_dir, "animation_mode"), "static");
        File.WriteAllText(Path.Combine(_dir, "animation_speed"), "5");

        new LinuxKeyboardController().SetAnimation("Breathing", 40, _dir).Should().BeTrue();

        File.ReadAllText(Path.Combine(_dir, "animation_mode")).Should().Be("breathing");
        File.ReadAllText(Path.Combine(_dir, "animation_speed")).Should().Be("10");
    }

    [Fact]
    public void SetAnimation_WithoutTheDriver_SaysWhyAndWritesNothing()
    {
        // The probed /sys paths never exist on a build machine.
        var keyboard = new LinuxKeyboardController();

        keyboard.SetAnimation("wave", 3).Should().BeFalse();

        keyboard.LastError.Should().Contain("omen-rgb-keyboard");
    }
}
