using AudioMixer.Core.Sonar;

namespace AudioMixer.Tests;

public class ChatMixTests
{
    [Fact]
    public void Centre_dial_leaves_both_at_full() =>
        Assert.Equal((1f, 1f), SonarEngine.ChatMixGains(SonarEngine.BalanceFromDial(100, 100)));

    [Fact]
    public void Full_game_silences_chat()
    {
        var (game, chat) = SonarEngine.ChatMixGains(SonarEngine.BalanceFromDial(100, 0));
        Assert.Equal(1f, game);
        Assert.Equal(0f, chat);
    }

    [Fact]
    public void Full_chat_silences_game()
    {
        var (game, chat) = SonarEngine.ChatMixGains(SonarEngine.BalanceFromDial(0, 100));
        Assert.Equal(0f, game);
        Assert.Equal(1f, chat);
    }

    [Fact]
    public void Matches_the_gain_read_back_from_Sonar()
    {
        // Measured live: dial at game 91 / chat 100 gave Game kSet_ChatMixGainLin = 0.835.
        var (game, chat) = SonarEngine.ChatMixGains(SonarEngine.BalanceFromDial(91, 100));
        Assert.Equal(0.835f, game, 0.001f);
        Assert.Equal(1f, chat);
    }

    [Theory]
    [InlineData(-5f)]
    [InlineData(5f)]
    public void Out_of_range_balance_is_clamped(float balance)
    {
        var (game, chat) = SonarEngine.ChatMixGains(balance);
        Assert.InRange(game, 0f, 1f);
        Assert.InRange(chat, 0f, 1f);
    }

    [Fact]
    public void Gains_change_monotonically_across_the_dial()
    {
        var previous = SonarEngine.ChatMixGains(-1f);
        for (var b = -0.95f; b <= 1f; b += 0.05f)
        {
            var current = SonarEngine.ChatMixGains(b);
            Assert.True(current.Game <= previous.Game + 1e-6f);
            Assert.True(current.Chat >= previous.Chat - 1e-6f);
            previous = current;
        }
    }
}
