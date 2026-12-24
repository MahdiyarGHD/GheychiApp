<p align="center">
  <img src="design/gheychi-icon.svg" width="120" alt="Gheychi">
</p>

<h1 align="center">Gheychi</h1>

<p align="center">
  <b>Your SMS inbox without the noise.</b><br>
  Spam is caught and set aside right here, on your phone.
</p>

<p align="center">
  <a href="README.md">فارسی</a> ·
  <a href="https://github.com/MahdiyarGHD/GheychiApp/releases/latest">Download the latest release</a> ·
  <a href="https://github.com/MahdiyarGHD/sms-spam-dataset">Dataset &amp; model</a> ·
  <a href="PRIVACY.md">Privacy Policy</a>
</p>

<p align="center">
  <a href="https://play.google.com/store/apps/details?id=ir.whdyr.gheychiapp"><img src="design/badges/google-play.svg" alt="Get it on Google Play"></a>
  <img src="design/badges/android.svg" alt="Android 7.0+">
  <img src="design/badges/avalonia.svg" alt="Avalonia 12">
  <img src="design/badges/aot.svg" alt=".NET 11 Native AOT">
  <img src="design/badges/model.svg" alt="Spam model on-device">
  <a href="LICENSE"><img src="design/badges/license.svg" alt="License: GPL-3.0"></a>
  <a href="#-support-gheychi"><img src="design/badges/donate.svg" alt="Donate"></a>
</p>

---

## Why Gheychi?

Every day brings a pile of ads, lotteries and unwanted texts. Each one buzzes with its own notification, pulls your attention away and breaks your focus, and the messages that matter get lost between them.

Gheychi ("scissors" in Persian) is a full SMS app for Android that recognises these messages with a machine-learning model **running on the phone itself** and quietly moves them to a Spam tab. No notification, no sound. Your messages are never sent to a server to be checked.

## ✂️ Key features

### On-device spam detection
- A lightweight spam model that runs fully offline on the phone.
- Spam never notifies or makes a sound, so it never breaks your focus.
- Three sensitivity levels (relaxed, balanced, strict) with an adjustable threshold.
- Saved contacts are never checked; any other sender can be marked as trusted.
- Old spam is cleared automatically after a period you choose.
- The detection model updates from inside the app, without installing a new version.
- A quiet daily summary ("X spam caught today") at a time you pick; tapping it opens the Spam tab.
- Spam analytics: counts over several periods, a 14-day chart, confidence, accuracy and top senders.
- Report a wrong call ("spam" / "not spam") and edit the text before it is sent, so anything personal can be taken out.

### A complete SMS app
- Full **multi-SIM** support: the receiving SIM on each message, a default SIM, and a fixed SIM per conversation.
- Emoji reactions, compatible with iPhone and Google Messages reactions.
- Archive conversations with a horizontal swipe.
- Fast search with filters for unread, starred, known, unknown, links and places, plus voice search.
- A profile for each conversation with its shared links, notification and SIM settings.
- Snooze a conversation (1 hour, 8 hours, until tomorrow morning, 1 week, or until turned back on).
- Pin conversations to the top of the inbox and reorder them by dragging.
- One-time codes are detected in messages, with a "Copy code" button in the chat and on the notification. A bank's dynamic password can be copied automatically (off by default).
- Deleted messages go to a Trash, where they can be restored.
- **Back up and restore** messages, folders and settings with a single file, optionally encrypted with a password.
- **Quick replies**: hold a received message to pick a ready answer. You can edit the list; off by default.
- Read and reply in a **small chat window** over the app you are using, or in Android chat bubbles (Android 11 and newer). Both are off by default.
- An optional notification when a sent message is delivered or fails.
- Reply straight from the notification, and hide message content on the lock screen.
- **Folders** as tabs above the inbox, with an unread count on each (99+ beyond that). Make your own with a name and an icon, or add smart ones: Unread, Contacts, Unknown, Senders, Codes, Failed, Drafts and Pinned.
- **Schedule a message** for a date and time (long-press the send button), and an optional **send delay** with Undo so a slip can be stopped before it goes out.

### Design
- A fully **Persian right-to-left** interface, and English.
- **Material You** colours on Android 12 and later, next to the built-in accent colours.
- On a Persian phone the app is named قیچی, and Latin text keeps its own font inside the Persian interface.
- Built to feel smooth: compiled to native code with Native AOT, so it opens fast, plus incremental loading and native animations.

## 🧠 Model & dataset

The spam model is trained in a separate repository, [sms-spam-dataset](https://github.com/MahdiyarGHD/sms-spam-dataset). The SMS dataset, the training code and every model version are published there, and Gheychi downloads new models from it.

Reports sent from the app help improve the dataset and future versions of the model.

## 🔒 Privacy

- Spam detection happens entirely on the phone; message text is never sent anywhere to be checked.
- Text leaves the phone only when you report a message yourself, after you have seen and edited it.
- Checking for spam model updates (and app updates in GitHub APK builds) only reads public GitHub files.
- See the full [Privacy Policy & Data Safety](PRIVACY.md) document for details.

## 📲 Install

- **Requires** Android 7.0 or newer.
- Download `Gheychi-x.y.z.apk` from the [releases page](https://github.com/MahdiyarGHD/GheychiApp/releases/latest) and install it; it runs on any phone. The smaller APKs each target one processor type: `arm64-v8a` for most phones, `armeabi-v7a` for older ones.
- On first launch, set Gheychi as the default SMS app: Android lets only the default SMS app receive and manage messages.
- New versions are checked for automatically once a day.

## 🛠️ Building from source

Requirements: .NET 11 SDK and the Android workload (`dotnet workload install android`), a JDK 17, and the Android NDK r27c (`sdkmanager "ndk;27.2.12479018"`). Release builds are compiled with Native AOT, which needs the NDK; Debug builds don't.

```bash
git clone https://github.com/MahdiyarGHD/GheychiApp.git
cd GheychiApp
dotnet build src/Gheychi.App/Gheychi.App.csproj -c Release -f net11.0-android -p:AndroidNdkDirectory=<android-sdk>/ndk/27.2.12479018
```

The spam model is not kept in the repository. The first build downloads its latest version from the [sms-spam-dataset](https://github.com/MahdiyarGHD/sms-spam-dataset) repository.

Running the tests:

```bash
dotnet test tests/Gheychi.Core.Tests
```

## 🧩 Project layout

| Folder | What's in it |
|---|---|
| `src/Gheychi.App` | The Avalonia app: pages, controls and Android-specific code |
| `src/Gheychi.Core` | Platform-independent logic: spam decisions, search, dates, notifications and updates |
| `src/Gheychi.Infrastructure` | The spam model, SQLite storage, update sources and reports |
| `tests/` | Unit tests for Core and Infrastructure |

## 💚 Support Gheychi

<p align="center">
  <a href="https://www.coffeete.ir/Whdyr"><img src="design/badges/coffeete.svg" alt="Buy me a coffee on Coffeete" height="56"></a>
</p>

<img src="design/badges/usdt-trc20.svg" alt="USDT on TRC20">

```
TRryZSfnuNrPq3VFrPjZvysvEE6N8cZUDo
```

<img src="design/badges/gram-ton.svg" alt="Gram on TON">

```
UQCxTBCTB78fWfS-n13BSuCm9rbQBZkF07o7OPkF6e9M--HQ
```

## 📄 License

Copyright © 2026 MahdiyarGHD. Gheychi is free software under the [GNU General Public License v3.0](LICENSE): you can use, study, change and share it, but any copy or modified version you distribute must stay open source, with its source code, under the same license.

---

<p align="center">Made with 💚 for a calmer inbox</p>
