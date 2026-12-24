# Glide 0.02

Glide kijkt live mee naar je scherm, luistert naar je stem en bedient muis en toetsenbord op Windows 10 (versie 2004 of nieuwer) en 11, 64-bits.

## Starten

1. Download [`Glide-0.02-map.zip`](https://github.com/gamer12320/Glide/raw/claude/glide-0.01/download/Glide-0.02-map.zip) (uitpakken en `Glide.exe` starten) of [`Glide-Setup-0.02.exe`](https://github.com/gamer12320/Glide/raw/claude/glide-0.01/download/Glide-Setup-0.02.exe) (installeert met snelkoppelingen). Je hebt geen administratorrechten nodig. De bestanden zijn niet digitaal ondertekend, dus Windows SmartScreen kan waarschuwen: kies **Meer informatie → Toch uitvoeren**. Noemt je virusscanner een bedreiging, zet hem dan niet uit en start Glide niet; meld het via Issues.
2. Plak bij **Instellingen** je Gemini API-sleutel ([Google AI Studio](https://aistudio.google.com/apikey)). Die wordt versleuteld opgeslagen voor jouw Windows-account.
3. Klik op **Test bediening** en raak de muis even niet aan. Je ziet per onderdeel GOED of FOUT, op elk scherm.
4. Klik op de bol (of `Ctrl+Alt+G`) en praat.

Stoppen: rode knop, `Ctrl+Alt+G`, of **twee keer Esc**. Glide laat dan meteen alle knoppen en toetsen los. Dempen: `Ctrl+Alt+M`.

## Modellen

| Model | API | Goed om te weten |
|---|---|---|
| Gemini 4 Live (`gemini-4-live`), standaard | `BidiGenerateContent` | Hoort je continu, ook terwijl Glide praat, en reageert zodra je even pauzeert. Typen kan ook. |
| Gemini Live Duplex 1 (`gemini-live-duplex-1`) | Live Interactions | Luistert, kijkt en praat echt tegelijk. Volgens Google is een betaalde API-sleutel nodig en werkt Engels het best. Geen getypte opdrachten. |

Beide modellen krijgen hooguit **één beeld per seconde**; dat is een grens van Google. Elke stap die een nieuw beeld nodig heeft duurt daardoor minstens ongeveer een seconde.

## Hoe een klik werkt

1. Elk beeld krijgt een framenummer. Glide onthoudt monitor, positie, resolutie en welke vensters er stonden.
2. De coördinaten 0–999 worden via dát frame omgerekend naar een fysieke pixel. Schaling (100–300%) en schermen links of boven het hoofdscherm (negatieve coördinaten) zitten daarin.
3. Glide vergelijkt de plek met het scherm van nu. Is die veranderd, dan volgt geen klik maar een nieuw beeld. Een tweede poging op dezelfde plek gaat altijd door, zodat bewegende beelden het klikken nooit blokkeren.
4. De muis gaat erheen, de positie wordt gecontroleerd en `SendInput` klikt. Een eigen meetpunt in de Windows-invoer telt of de klik echt is doorgegeven.

Er wordt nergens naar een UI-element gezocht om te kunnen klikken. Alleen om riskante knoppen te herkennen leest Glide, maximaal 0,18 seconde, de naam onder de muis. Geen antwoord betekent gewoon: klikken.

## Diagnose

Elke actie eindigt in een bevestiging of een van deze codes (Instellingen → **Diagnose**, of `%LOCALAPPDATA%\Glide\logs`):

| Code | Betekenis |
|---|---|
| `screen_changed`, `stale_frame` | Het scherm veranderde na het beeld; Glide vraagt nieuwe coördinaten |
| `duplicate_click` | Dezelfde klik kwam twee keer; de tweede is tegengehouden |
| `bad_coordinates` | Coördinaten ontbreken of vallen buiten het beeld |
| `elevated_window` | Het venster draait als administrator: gebruik **Start als administrator** |
| `desktop_locked` | Vergrendeld scherm of UAC-venster; Windows staat geen invoer toe |
| `input_rejected`, `input_not_observed`, `cursor_mismatch` | Windows of een ander programma hield de invoer tegen |
| `denied_by_user` | Jij koos Weigeren |
| `skipped` | Overgeslagen omdat de stap ervoor mislukte |

Beelden, geluid, getypte tekst en je sleutel komen niet in het logbestand.

## Veiligheid

Gewone acties gaan vanzelf. Voor betalen, verzenden, verwijderen, installeren, wachtwoordvelden en ingrijpende opdrachten in een opdrachtvenster vraagt Glide toestemming in de balk. Dat gebeurt als het model dat aangeeft én als Glide het zelf herkent. Glide kan niet zelf op **Toestaan** klikken. Herkenning is nooit volledig: houd het scherm in de gaten bij belangrijke zaken.

Tijdens een sessie gaan schermbeelden en microfoongeluid naar Google. Sluit privévensters die je niet wilt delen.

## OBS

Standaard is de balk onzichtbaar in opnames. Zet **Toon de Glide-balk in OBS** aan om hem in Schermopname te zien, of kies in OBS Vensteropname → Glide.

## Spellen

- **Minecraft**: speel in een venster of randloos, niet in exclusief volledig scherm. Zeg "speel Minecraft-modus". Bouwen, lopen en verzamelen kan; met één beeld per seconde is snel vechten niet realistisch.
- **Schaken**: zeg "schaakmodus". Glide bepaalt zelf zetten zonder schaakprogramma, dus verwacht geen hoog niveau. Gebruik het niet in partijen om rating tegen mensen.

## Grenzen

- UAC-vensters en het vergrendelscherm kan geen enkel programma bedienen.
- Spellen met anti-cheat kunnen invoer weigeren.
- Met luidsprekers dempt Glide de microfoon tegen echo; een koptelefoon werkt beter om erdoorheen te praten.
- Bij Duplex 1 kan Glide een stilgevallen lange taak niet zelf aansporen, omdat dat model geen tekst accepteert. Zeg dan "ga door".

## Zelf bouwen en testen

- Windows: `build.cmd` (nodig: .NET 10 SDK). Linux: `./build.sh` (ook nodig: `nsis`).
- `Glide.exe --selftest rapport.txt` bedient een apart testprogramma met echte muis- en toetsenbordinvoer en controleert wat dat programma ontving.
- `tests/mock_gemini.py` speelt beide Gemini-protocollen na en controleert elk bericht met Googles SDK.
- `.github/workflows/windows.yml` draait de bedieningstest op Windows Server 2022 en 2025. Ook de bestanden in `download` worden zo getest.

Handschrift: Hershey-vectorfont, via het MIT-pakket [HersheyFonts](https://github.com/apshu/HersheyFonts). Geluid: [NAudio](https://github.com/naudio/NAudio) (MIT).
