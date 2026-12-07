using Naravel.Queue.Kafka;

namespace Naravel.Queue.Providers.Tests;

public sealed class KafkaOffsetCommitTrackerTests
{
    [Fact]
    public void Later_ack_does_not_advance_past_an_unacknowledged_record()
    {
        var tracker = new KafkaOffsetCommitTracker();
        tracker.RecordDelivered(12);
        tracker.RecordDelivered(13);
        var committed = new List<long>();

        tracker.Acknowledge(13, committed.Add);
        committed.Should().BeEmpty();

        tracker.Acknowledge(12, committed.Add);
        committed.Should().ContainSingle().Which.Should().Be(14);
    }

    [Fact]
    public void Commit_candidates_follow_delivery_order_when_offsets_have_gaps()
    {
        var tracker = new KafkaOffsetCommitTracker();
        tracker.RecordDelivered(3);
        tracker.RecordDelivered(8);
        var committed = new List<long>();
        tracker.Acknowledge(8, committed.Add);
        tracker.Acknowledge(3, committed.Add);
        committed.Should().ContainSingle().Which.Should().Be(9);
    }

    [Fact]
    public void Commit_failure_does_not_acknowledge_or_skip_the_offset()
    {
        var tracker = new KafkaOffsetCommitTracker();
        tracker.RecordDelivered(12);
        tracker.RecordDelivered(13);

        var act = () => tracker.Acknowledge(12, _ => throw new InvalidOperationException("commit failed"));
        act.Should().Throw<InvalidOperationException>().WithMessage("commit failed");

        var committed = new List<long>();
        tracker.Acknowledge(13, committed.Add);
        committed.Should().BeEmpty();

        tracker.Acknowledge(12, committed.Add);
        committed.Should().ContainSingle().Which.Should().Be(14);
    }
}