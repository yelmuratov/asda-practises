using HotelBooking.Notifications;
using HotelBooking.Notifications.Internal;

namespace HotelBooking.Tests;

// P12c Step 2: the outbox, the relay and the email service, with lists in place of the outbox table, the
// broker and the emails table. The order of what happens is the whole point, so one log records it all.
public class OutboxTests
{
    private static readonly Confirmation Maya = new("R101", "maya@example.com", "R7", new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 14));
    private static readonly Note MayasNote = new(9001, ConfirmationNote.Event, "R101", ConfirmationNote.Payload(Maya));

    // Stands in for the app dying: nothing after it runs.
    private class Crash : Exception;

    // The outbox table as a list. Unsent notes are handed out oldest first.
    private class ListOutbox(List<string> log, params Note[] notes) : IOutbox
    {
        private readonly HashSet<long> _sent = [];

        public Note? LockNextUnsent() => notes.FirstOrDefault(note => !_sent.Contains(note.Id));

        public void MarkSent(long noteId)
        {
            _sent.Add(noteId);
            log.Add($"mark {noteId}");
        }
    }

    // The broker as a list: every publish is kept, repeats included.
    private class ListBroker(List<string> log) : IPublisher
    {
        public void Publish(Note note) => log.Add($"publish {note.Id}");
    }

    // The emails table as a set of note ids.
    private class SetEmailLog : IEmailLog
    {
        private readonly HashSet<long> _handled = [];
        public bool Record(long noteId, string reservationId) => _handled.Add(noteId);
    }

    [Fact]
    public void The_relay_publishes_a_note_before_it_marks_it_sent()
    {
        var log = new List<string>();
        var outbox = new ListOutbox(log, MayasNote);

        Assert.True(Relay.RelayOne(outbox, new ListBroker(log), _ => { }));
        Assert.False(Relay.RelayOne(outbox, new ListBroker(log), _ => { })); // nothing left

        Assert.Equal(["publish 9001", "mark 9001"], log);
    }

    [Fact]
    public void A_relay_that_dies_before_marking_publishes_the_note_again()
    {
        var log = new List<string>();
        var outbox = new ListOutbox(log, MayasNote);

        Assert.Throws<Crash>(() => Relay.RelayOne(outbox, new ListBroker(log), _ => throw new Crash()));
        Relay.RelayOne(outbox, new ListBroker(log), _ => { }); // the restarted app

        Assert.Equal(["publish 9001", "publish 9001", "mark 9001"], log); // twice, never zero times
    }

    [Fact]
    public void A_note_handed_over_twice_sends_one_email()
    {
        var emails = new SetEmailLog();
        var sender = new FakeNotificationSender();

        // The same note, published twice by the relay: two entries in the broker, one note id.
        Assert.True(EmailService.Handle(new Delivery("1-0", MayasNote), emails, sender));
        Assert.False(EmailService.Handle(new Delivery("2-0", MayasNote), emails, sender));

        Assert.Equal(["R101"], sender.Sent);
    }
}
