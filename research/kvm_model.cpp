// Offline design model. No devices, sockets, system hooks or desktop changes.
// Build with C++20. The test runner uses no third-party dependencies.
#include <compare>
#include <cstdint>
#include <cstdlib>
#include <iostream>
#include <set>
#include <vector>

namespace model {

using Id = std::uint64_t;
enum class Phase {
    local, requesting, remote, releasing, preparing, attaching, first_frame,
    extended, restoring, repair
};

enum class Event {
    connected, disconnected, start_audio, stop_audio, hold, release, take_input,
    toggle, emergency, retry, granted, released, viewer_ready, attached, presented,
    input_expired, video_error, timeout, restored, restore_failed
};

struct State {
    Phase phase = Phase::local;
    bool online = false;
    bool audio = false;
    bool held = false;
    Id operation = 0;
    auto operator<=>(const State&) const = default;

    [[nodiscard]] bool sends_input() const { return phase == Phase::remote; }

    [[nodiscard]] bool desktop_may_have_changed() const {
        return phase == Phase::attaching || phase == Phase::first_frame ||
               phase == Phase::extended || phase == Phase::restoring || phase == Phase::repair;
    }

    // The controller allocates a fresh id for every new request and rollback.
    // An event with an old id cannot complete a later operation of the same kind.
    void start(Phase next) {
        ++operation;
        phase = next;
    }

    void cancel() {
        if (phase == Phase::local || phase == Phase::restoring || phase == Phase::repair) return;
        start(desktop_may_have_changed() ? Phase::restoring : Phase::local);
    }

    // Commands up to retry assume the current, authorized local session.
    // Each asynchronous result (including errors) carries the operation id.
    void accept(Event event, Id ticket) {
        using enum Event;
        if (event >= granted && ticket != operation) return;
        switch (event) {
        case connected: online = true; break;
        case disconnected:
            online = false;
            audio = false;
            cancel();
            break;
        case start_audio: audio = online; break;
        case stop_audio: audio = false; break;
        case hold:
            held = true;
            if (phase == Phase::requesting) cancel();
            break;
        case release: held = false; break;
        case take_input:
            if (phase == Phase::local && online && !held) start(Phase::requesting);
            break;
        case toggle:
            if (held || !online) break;
            if (phase == Phase::local) start(Phase::preparing);
            else if (phase == Phase::remote) start(Phase::releasing);
            else if (phase == Phase::extended) cancel();
            break;
        case emergency: cancel(); break;
        case input_expired:
            if (phase == Phase::remote) cancel();
            break;
        case video_error:
            if (phase == Phase::releasing || phase == Phase::preparing ||
                desktop_may_have_changed()) cancel();
            break;
        case retry:
            if (phase == Phase::repair) start(Phase::restoring);
            break;
        case granted:
            if (phase == Phase::requesting) phase = Phase::remote;
            break;
        case released:
            if (phase == Phase::releasing) phase = Phase::preparing;
            break;
        case viewer_ready:
            if (phase == Phase::preparing) phase = Phase::attaching;
            break;
        case attached:
            if (phase == Phase::attaching) phase = Phase::first_frame;
            break;
        case presented:
            if (phase == Phase::first_frame) phase = Phase::extended;
            break;
        case timeout:
            if (phase == Phase::restoring) phase = Phase::repair;
            else if (phase != Phase::extended && phase != Phase::remote) cancel();
            break;
        case restored:
            if (phase == Phase::restoring) phase = Phase::local;
            break;
        case restore_failed:
            if (phase == Phase::restoring) phase = Phase::repair;
            break;
        }
    }

    void apply(Event event) { accept(event, operation); }
};

// Receiver for one paired peer. Time is simulated in local monotonic ticks.
// Input cannot prolong a lease. Only a new, valid heartbeat can renew it.
struct Receiver {
    Id last_grant = 0;
    Id next_sequence = 1;
    Id deadline = 0;
    Id interval = 0;
    Id last_probe = 0;
    bool pending = false;
    bool active = false;
    bool held = false; // One abstract remote button, never a physical key.

    void revoke() { active = held = pending = false; }
    void tick(Id now) { if (active && now >= deadline) revoke(); }

    bool grant(Id id, Id now, Id duration) {
        tick(now);
        if (active || id <= last_grant || duration == 0) return false;
        last_grant = id;
        next_sequence = 1;
        interval = duration;
        last_probe = 0;
        deadline = now + duration;
        active = true;
        return true;
    }

    // Only a matching response to the latest local probe may extend the lease.
    Id probe(Id now) {
        tick(now);
        if (!active) return 0;
        pending = true;
        return ++last_probe;
    }

    bool renew(Id id, Id response, Id now) {
        tick(now);
        if (!active || !pending || id != last_grant || response != last_probe) return false;
        pending = false;
        deadline = now + interval;
        return true;
    }

    bool input(Id id, Id sequence, bool down, Id now) {
        tick(now);
        if (!active || id != last_grant || sequence < next_sequence) return false;
        if (sequence != next_sequence) {
            revoke();
            return false;
        }
        ++next_sequence;
        held = down;
        return true;
    }
};

void require(bool ok, const char* reason) {
    if (!ok) {
        std::cerr << "FAIL: " << reason << '\n';
        std::exit(EXIT_FAILURE);
    }
}

void scenarios() {
    using enum Event;
    State s;
    s.apply(connected);
    s.apply(start_audio);
    s.apply(take_input);
    const auto old_grant = s.operation;
    s.apply(hold);
    s.apply(release);
    s.apply(take_input);
    s.accept(granted, old_grant);
    require(!s.sends_input(), "cancelled grant");
    s.apply(granted);
    require(s.sends_input(), "new grant");
    const auto expired = s.operation;
    s.accept(input_expired, expired);
    require(!s.sends_input() && s.audio && s.online, "isolated input channel failure");
    s.apply(take_input);
    s.apply(granted);
    s.accept(input_expired, expired);
    require(s.sends_input(), "old lease interrupted current input");
    s.apply(toggle);
    s.apply(viewer_ready);
    require(s.phase == Phase::releasing && !s.sends_input(), "release before display");
    s.apply(released);
    s.apply(viewer_ready);
    s.apply(attached);
    const auto old_display = s.operation;
    s.apply(timeout);
    require(s.phase == Phase::restoring && s.audio, "rollback without audio restart");
    s.apply(restore_failed);
    s.apply(take_input);
    require(s.phase == Phase::repair, "no remote input before recovery");
    s.apply(retry);
    s.apply(restored);

    for (int cycle = 0; cycle < 100; ++cycle) {
        s.apply(toggle);
        s.apply(toggle);
        s.apply(viewer_ready);
        s.apply(attached);
        s.accept(presented, old_display);
        require(s.phase == Phase::first_frame, "stale first frame");
        s.apply(presented);
        s.accept(video_error, old_display);
        require(s.phase == Phase::extended && s.audio, "stale error stopped new display");
        s.apply(toggle);
        s.apply(restored);
        require(s.phase == Phase::local && s.audio, "round trip");
    }
    s.apply(disconnected);
    s.apply(connected);
    require(!s.audio && !s.sends_input(), "no automatic resume");

    Receiver b;
    require(b.grant(1, 0, 10) && b.input(1, 1, true, 1), "first press");
    require(!b.input(1, 1, false, 2) && b.held, "duplicate");
    require(!b.input(1, 2, true, 10) && !b.held, "expiry at exact deadline");
    require(!b.grant(1, 11, 10) && b.grant(2, 11, 10), "retired grant");
    require(!b.input(1, 2, true, 12) && !b.held, "event from old grant");
    require(b.input(2, 1, true, 13), "new grant valid");
    require(!b.input(2, 3, false, 14) && !b.active && !b.held, "sequence gap");
    require(b.grant(3, 15, 10) && b.input(3, 1, true, 16), "hold during renewal");
    const auto first = b.probe(17);
    const auto second = b.probe(19);
    require(!b.renew(3, first, 20) && b.renew(3, second, 21), "outdated probe");
    require(!b.renew(3, second, 22), "duplicate response");
    const auto last = b.probe(26);
    require(last && b.held && b.active, "live lease");
    require(!b.renew(3, last, 31) && !b.active && !b.held, "late heartbeat");
}

// Exhaust the finite state graph. Normalize the absolute id: this model only
// tests whether a completion id is current or stale, never its absolute value.
void explore() {
    using enum Event;
    std::vector<State> pending(1);
    std::set<State> seen{State{}};
    std::size_t transitions = 0;
    for (std::size_t i = 0; i < pending.size(); ++i) {
        const State before = pending[i];
        for (int n = 0; n <= static_cast<int>(restore_failed); ++n) {
            const Event event = static_cast<Event>(n);
            const int variants = event >= granted ? 2 : 1;
            for (int stale = 0; stale < variants; ++stale) {
                State after = before;
                // Use a smaller id for a delayed result from a previous operation.
                after.operation = 2;
                const State snapshot = after;
                after.accept(event, stale ? 1 : 2);
                ++transitions;
                if (stale) require(after == snapshot, "stale completion changed state");
                if (event != disconnected && event != start_audio && event != stop_audio)
                    require(after.audio == before.audio, "audio coupled to display");
                if (!after.online)
                    require(!after.audio && !after.sends_input() &&
                            (after.phase == Phase::local || after.phase == Phase::restoring ||
                             after.phase == Phase::repair), "offline state");
                if (event == emergency || event == disconnected)
                    require(!after.sends_input() && after.phase != Phase::extended,
                            "local recovery");
                if (event == input_expired && !stale)
                    require(!after.sends_input(), "expired remote control");
                if (after.sends_input() && !before.sends_input())
                    require(before.phase == Phase::requesting && event == granted &&
                            !before.held && !stale, "unauthorized change of target");
                if (after.phase == Phase::extended && before.phase != Phase::extended)
                    require(before.phase == Phase::first_frame && event == presented &&
                            !stale, "unconfirmed video");
                if (before.desktop_may_have_changed() && !after.desktop_may_have_changed())
                    require(before.phase == Phase::restoring && event == restored && !stale,
                            "skipped restoration");
                after.operation = 0;
                if (seen.insert(after).second) pending.push_back(after);
            }
        }
    }
    std::cout << "PASS: " << seen.size() << " normalized states, " << transitions
              << " transitions, 100 simulated display cycles, receiver checks\n";
}
} // namespace model

int main() {
    model::scenarios();
    model::explore();
}
