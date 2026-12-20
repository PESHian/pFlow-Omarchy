#include "pflow_ime_protocol.h"

#include <fcitx-utils/capabilityflags.h>
#include <fcitx-utils/event.h>
#include <fcitx-utils/key.h>
#include <fcitx/addonfactory.h>
#include <fcitx/addoninstance.h>
#include <fcitx/addonmanager.h>
#include <fcitx/candidatelist.h>
#include <fcitx/event.h>
#include <fcitx/inputcontext.h>
#include <fcitx/inputpanel.h>
#include <fcitx/instance.h>
#include <fcitx/surroundingtext.h>
#include <fcitx/text.h>

#include <cerrno>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <string>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>
#include <vector>

namespace {

bool is_trigger_key(const fcitx::Key &key, uint32_t trigger_evdev) {
    fcitx::KeySym sym = key.sym();
    switch (trigger_evdev) {
    case 97u: return sym == FcitxKey_Control_R;
    case 126u: return sym == FcitxKey_Super_R || sym == FcitxKey_Meta_R;
    case 100u: return sym == FcitxKey_Alt_R || sym == FcitxKey_ISO_Level3_Shift;
    default: break;
    }
    if (trigger_evdev >= 59u && trigger_evdev <= 68u) {
        return sym == static_cast<fcitx::KeySym>(FcitxKey_F1 + (trigger_evdev - 59u));
    }
    if (trigger_evdev == 87u) return sym == FcitxKey_F11;
    if (trigger_evdev == 88u) return sym == FcitxKey_F12;
    if (trigger_evdev >= 183u && trigger_evdev <= 194u) {
        return sym == static_cast<fcitx::KeySym>(FcitxKey_F13 + (trigger_evdev - 183u));
    }
    return false;
}

class PFlowModule final : public fcitx::AddonInstance {
public:
    explicit PFlowModule(fcitx::Instance *instance) : instance_(instance) {
        pflow_ime_guard_init(&guard_);
        resolve_socket_path();

        auto on_ic = [this](fcitx::Event &event) {
            auto &iev = static_cast<fcitx::InputContextEvent &>(event);
            auto *ic = iev.inputContext();
            if (!ic) return;

            if (event.type() == fcitx::EventType::InputContextFocusOut) {
                fcitx::InputContext *tic = take_ic_.get();
                if (ic == tic) {
                    notify_ended(ic, "focus_out", ic->frontendName() == "wayland_v2");
                }
                if (ic == focused_ic_) {
                    if (ic != tic) notify_ended(ic, "focus_out", ic->frontendName() == "wayland_v2");
                    pflow_ime_guard_on_focus_changed(&guard_, false, false, false, true);
                    focused_ic_ = nullptr;
                    send_focus_state();
                }
                return;
            }
            if (event.type() == fcitx::EventType::InputContextReset) {
                fcitx::InputContext *tic = take_ic_.get();
                if (ic == tic || ic == focused_ic_) {
                    notify_ended(ic, "reset", true);
                }
                return;
            }
            if (event.type() == fcitx::EventType::InputContextSurroundingTextUpdated) {
                if (ic == focused_ic_) {
                    bool sel = ic->surroundingText().isValid() && ic->surroundingText().cursor() != ic->surroundingText().anchor();
                    if (sel != guard_.has_selection) { guard_.has_selection = sel; send_focus_state(); }
                }
                return;
            }
            if (!ic->hasFocus()) return;
            bool switched = (focused_ic_ != nullptr && focused_ic_ != ic);
            focused_ic_ = ic;
            update_guard_from_ic(ic, switched);
            send_focus_state();
        };

        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextFocusIn, fcitx::EventWatcherPhase::Default, on_ic));
        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextFocusOut, fcitx::EventWatcherPhase::PreInputMethod, on_ic));
        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextCapabilityChanged, fcitx::EventWatcherPhase::Default, on_ic));
        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextSurroundingTextUpdated, fcitx::EventWatcherPhase::Default, on_ic));
        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextReset, fcitx::EventWatcherPhase::PreInputMethod, on_ic));
        watchers_.emplace_back(instance_->watchEvent(
            fcitx::EventType::InputContextKeyEvent, fcitx::EventWatcherPhase::PreInputMethod,
            [this](fcitx::Event &event) {
                auto &kev = static_cast<fcitx::KeyEvent &>(event);
                if (!guard_.preedit_open || kev.isRelease()) return;
                if (is_trigger_key(kev.key(), guard_.trigger_key) || is_trigger_key(kev.rawKey(), guard_.trigger_key)) return;
                fcitx::InputContext *tic = take_ic_.get() ? take_ic_.get() : focused_ic_;
                const auto raw = kev.rawKey();
                const char *reason = "key";
                if (!raw.states() && !kev.key().states()) {
                    switch (raw.sym()) {
                    case FcitxKey_Return: reason = "editor_return"; break;
                    case FcitxKey_KP_Enter: reason = "editor_keypad"; break;
                    case FcitxKey_Shift_L: reason = "editor_left"; break;
                    case FcitxKey_Shift_R: reason = "editor_right"; break;
                    default: break;
                    }
                }
                if (tic) notify_ended(tic, reason, false);
            }));

        try_connect();
        reconnect_ev_ = instance_->eventLoop().addTimeEvent(
            CLOCK_MONOTONIC, 0, 1000000,
            [this](fcitx::EventSourceTime *ev, uint64_t now) {
                if (sock_fd_ < 0) try_connect();
                ev->setNextInterval(1000000);
                ev->setTime(now + 1000000);
                ev->setOneShot();
                return true;
            });
    }

    ~PFlowModule() override {
        disconnect_socket();
        reconnect_ev_.reset();
    }

private:
    void resolve_socket_path() {
        const char *override_sock = std::getenv("PFLOW_IME_SOCKET");
        if (override_sock && override_sock[0] == '/') {
            sock_path_ = override_sock;
            return;
        }
        const char *rt = std::getenv("XDG_RUNTIME_DIR");
        if (!rt || rt[0] != '/') return;
        std::string base(rt);
        while (base.size() > 1 && base.back() == '/') base.pop_back();
        sock_path_ = base + "/pflow-ime.sock";
    }

    void clear_preedit(fcitx::InputContext *ic) {
        if (!ic) return;
        ic->inputPanel().setClientPreedit(fcitx::Text());
        ic->updatePreedit(true);
    }

    void update_preedit(fcitx::InputContext *ic, const char *utf8) {
        if (!ic || !utf8) return;
        fcitx::Text t;
        if (utf8[0] != '\0') {
            t.append(utf8, fcitx::TextFormatFlag::Underline);
            t.setCursor(static_cast<int>(std::strlen(utf8)));
        }
        ic->inputPanel().setClientPreedit(t);
        ic->updatePreedit(true);
    }

    void notify_ended(fcitx::InputContext *ic, const char *reason, bool mark_leftover) {
        if (!guard_.preedit_open) return;
        clear_preedit(ic);
        char ev[256];
        size_t n = pflow_ime_guard_on_composition_ended(&guard_, reason, mark_leftover, ev, sizeof(ev));
        if (n > 0) write_all(ev, n);
    }

    bool query_other_composing(fcitx::InputContext *ic) const {
        if (!ic || guard_.preedit_open) return false;
        const auto &panel = ic->inputPanel();
        if (!panel.clientPreedit().empty() || !panel.preedit().empty()) return true;
        auto cand = panel.candidateList();
        return cand && !cand->empty();
    }

    void update_guard_from_ic(fcitx::InputContext *ic, bool switched) {
        bool pw = ic->capabilityFlags().test(fcitx::CapabilityFlag::Password) || ic->capabilityFlags().test(fcitx::CapabilityFlag::Sensitive);
        guard_.preedit_cap = ic->capabilityFlags().test(fcitx::CapabilityFlag::Preedit);
        guard_.has_selection = ic->surroundingText().isValid() && ic->surroundingText().cursor() != ic->surroundingText().anchor();
        guard_.other_composing = query_other_composing(ic);
        pflow_ime_guard_on_focus_changed(&guard_, true, pw, false, switched);
    }

    void send_focus_state() {
        if (sock_fd_ < 0) return;
        char buf[1024];
        bool focused = focused_ic_ != nullptr;
        std::string prog = focused ? focused_ic_->program() : "";
        size_t n = pflow_ime_make_focus_with_gen(focused, guard_.is_password, guard_.is_terminal,
            focused && guard_.preedit_cap, focused && guard_.has_selection, focused && guard_.other_composing,
            prog.c_str(), "", "", guard_.focus_gen, buf, sizeof(buf));
        if (n > 0) write_all(buf, n);
    }

    void disconnect_socket() {
        sock_ev_.reset();
        if (sock_fd_ >= 0) {
            ::close(sock_fd_);
            sock_fd_ = -1;
        }
        read_buf_.clear();
        fcitx::InputContext *tic = take_ic_.get() ? take_ic_.get() : focused_ic_;
        if (guard_.preedit_open && tic) clear_preedit(tic);
        take_ic_.unwatch();
        guard_.active_take = false;
        guard_.active_nonce[0] = '\0';
        guard_.preedit_open = false;
        guard_.live_stopped = false;
        guard_.ended_by_app = false;
        guard_.preedit_chars = 0;
    }

    void write_all(const char *data, size_t len) {
        if (sock_fd_ < 0 || !data || len == 0) return;
        size_t sent = 0;
        while (sent < len) {
            ssize_t n = ::send(sock_fd_, data + sent, len - sent, MSG_NOSIGNAL);
            if (n > 0) {
                sent += static_cast<size_t>(n);
            } else if (n < 0 && errno == EINTR) {
                continue;
            } else {
                disconnect_socket();
                return;
            }
        }
    }

    void handle_line(const std::string &line) {
        bool is_begin = (line.find("\"begin_take\"") != std::string::npos);
        if (is_begin && (!focused_ic_ || !focused_ic_->hasFocus())) {
            auto *mr = instance_->mostRecentInputContext();
            if (mr && mr->hasFocus()) {
                focused_ic_ = mr;
                update_guard_from_ic(mr, false);
            }
        }
        fcitx::InputContext *cur = is_begin ? focused_ic_ : (take_ic_.get() ? take_ic_.get() : focused_ic_);
        if (cur) {
            guard_.other_composing = query_other_composing(cur);
            guard_.has_selection = cur->surroundingText().isValid() &&
                                   cur->surroundingText().cursor() != cur->surroundingText().anchor();
        }
        fcitx::InputContext *prev_tic = take_ic_.get();
        static pflow_ime_actions_t act;
        pflow_ime_guard_handle_frame(&guard_, line.c_str(), &act);

        if (act.clear_preedit) {
            clear_preedit(prev_tic ? prev_tic : cur);
        }
        if (is_begin) {
            if (guard_.active_take && cur) take_ic_ = cur->watch();
            else take_ic_.unwatch();
        } else if (!guard_.active_take) {
            take_ic_.unwatch();
        }
        if (act.update_preedit && take_ic_.get()) {
            update_preedit(take_ic_.get(), act.text);
        }
        /* Hyprland delivery is always base GuardedPasteInserter; never commit from this module. */
        if (act.commit_text) {
            pflow_ime_make_ack("", false, "unsupported", act.reply, sizeof(act.reply));
        }
        if (act.reply[0] != '\0') {
            write_all(act.reply, std::strlen(act.reply));
        }
    }

    void on_socket_readable(fcitx::IOEventFlags flags) {
        if (flags.testAny(fcitx::IOEventFlags{fcitx::IOEventFlag::Err, fcitx::IOEventFlag::Hup})) {
            disconnect_socket();
            return;
        }
        char buf[4096];
        for (;;) {
            ssize_t n = ::recv(sock_fd_, buf, sizeof(buf), 0);
            if (n > 0) {
                if (read_buf_.size() + static_cast<size_t>(n) > PFLOW_IME_MAX_TEXT + 1024) {
                    disconnect_socket();
                    return;
                }
                read_buf_.append(buf, static_cast<size_t>(n));
                size_t nl;
                while ((nl = read_buf_.find('\n')) != std::string::npos) {
                    std::string line = read_buf_.substr(0, nl);
                    read_buf_.erase(0, nl + 1);
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    if (!line.empty()) handle_line(line);
                    if (sock_fd_ < 0) return;
                }
            } else if (n == 0) {
                disconnect_socket();
                return;
            } else {
                if (errno == EAGAIN || errno == EWOULDBLOCK) break;
                if (errno == EINTR) continue;
                disconnect_socket();
                return;
            }
        }
    }

    void try_connect() {
        if (sock_fd_ >= 0 || sock_path_.empty()) return;
        sockaddr_un addr{};
        if (sock_path_.size() >= sizeof(addr.sun_path)) return;

        int fd = ::socket(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
        if (fd < 0) return;

        addr.sun_family = AF_UNIX;
        std::memcpy(addr.sun_path, sock_path_.c_str(), sock_path_.size() + 1);
        if (::connect(fd, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0) {
            ::close(fd);
            return;
        }

        sock_fd_ = fd;
        read_buf_.clear();
        sock_ev_ = instance_->eventLoop().addIOEvent(
            sock_fd_,
            fcitx::IOEventFlags{fcitx::IOEventFlag::In, fcitx::IOEventFlag::Err, fcitx::IOEventFlag::Hup},
            [this](fcitx::EventSourceIO *, int, fcitx::IOEventFlags flags) {
                on_socket_readable(flags);
                return sock_fd_ >= 0;
            });

        char hello[128];
        size_t n = pflow_ime_make_hello("fcitx5", hello, sizeof(hello));
        if (n > 0) write_all(hello, n);
        if (sock_fd_ >= 0) {
            if (!focused_ic_) {
                auto *mr = instance_->mostRecentInputContext();
                if (mr && mr->hasFocus()) {
                    focused_ic_ = mr;
                    update_guard_from_ic(mr, false);
                }
            }
            send_focus_state();
        }
    }

    fcitx::Instance *instance_;
    std::string sock_path_;
    int sock_fd_ = -1;
    std::string read_buf_;
    pflow_ime_guard_t guard_{};
    fcitx::InputContext *focused_ic_ = nullptr;
    fcitx::TrackableObjectReference<fcitx::InputContext> take_ic_;
    std::unique_ptr<fcitx::EventSourceIO> sock_ev_;
    std::unique_ptr<fcitx::EventSourceTime> reconnect_ev_;
    std::vector<std::unique_ptr<fcitx::HandlerTableEntry<fcitx::EventHandler>>> watchers_;
};

class PFlowModuleFactory final : public fcitx::AddonFactory {
public:
    fcitx::AddonInstance *create(fcitx::AddonManager *manager) override {
        return new PFlowModule(manager->instance());
    }
};

} // namespace

FCITX_ADDON_FACTORY(PFlowModuleFactory)
