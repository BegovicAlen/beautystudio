# BeautyStudio

BeautyStudio je Flutter aplikacija za Android i Windows, s ASP.NET Core API-jem, SQL Server bazom, RabbitMQ brokerom i odvojenim workerom za obavijesti u aplikaciji.

## Pokretanje backenda

1. U folderu `backend` raspakovati `.env-tajne.zip` (šifra je dostavljena kroz DLWMS). Arhiva sadrži `.env` koji se raspakuje u isti folder `backend`.
2. Pokrenuti Docker Desktop, pa iz foldera `backend` izvršiti:

```powershell
docker compose up --build
```

API je dostupan na `http://localhost:5000`, a provjera rada na `http://localhost:5000/health`. Pri pokretanju se automatski primjenjuju EF Core migracije i upisuju testni podaci.

Compose pokreće četiri servisa: `api`, `worker`, `rabbitmq`, `sqlserver`. Baza, RabbitMQ i upload slike koriste trajne Docker volumene. `SEED_DEMO_DATA=true` priprema demonstracijske korisnike i, u praznoj bazi rezervacija, termine, recenzije i naplate na mjestu. Postojeći korisnički podaci se čuvaju.

Za vlastitu konfiguraciju umjesto arhive može se kopirati `backend/.env.example` u `backend/.env` i zamijeniti primjere lozinki i `JWT_KEY`.

## Pokretanje desktop i mobilne aplikacije

Gotovi build fajlovi nalaze se u prilogu GitHub Release-a (ZIP `fit-build-GGGG-MM-DD.zip`), a ne u Git historiji repozitorija.

- **Windows:** raspakovati ZIP i pokrenuti `beautystudio_aplikacija/build/windows/x64/runner/Release/beautystudio_aplikacija.exe`. Folder sadrži sve potrebne DLL-ove (uključujući Visual C++ runtime) i folder `data`, pa Flutter nije potrebno instalirati. API adresa je `http://localhost:5000`.
- **Android:** u Android emulatoru (AVD) obrisati staru verziju aplikacije, prevući `beautystudio_aplikacija/build/app/outputs/flutter-apk/app-release.apk` u emulator i pokrenuti aplikaciju. API adresa je `http://10.0.2.2:5000`.

## Korisnički podaci za pristup

| Kontekst | Korisničko ime | Lozinka | Uloga |
| --- | --- | --- | --- |
| Desktop verzija | `desktop` | `test` | Owner (vlasnik salona) |
| Mobilna verzija | `mobile` | `test` | Client |
| Desktop – administrator | `admin` | `test` | Admin |

Prijava prihvata korisničko ime ili email: `POST /api/auth/login` sa `usernameOrEmail` i `password` u body-ju.

## Pokretanje iz izvornog koda

Nakon što backend radi, Flutter se pokreće s adresom API-ja za odgovarajuće okruženje:

```powershell
# Android emulator
flutter run --dart-define=API_BASE_URL=http://10.0.2.2:5000

# Windows desktop
flutter run -d windows --dart-define=API_BASE_URL=http://localhost:5000
```

Fajl `backend/.env` se ne postavlja na Git. Fajlovi `.env.example` su predlošci konfiguracije.

## Funkcionalnosti i uloge

- Gost: početna, katalog i kategorije, galerija s pretragom i filterom, blog, salon, kontakt forma i FAQ, uz pristup prijavi i registraciji. Pristup je usklađen s originalnom prijavom teme.
- Klijent: rezervacija, otkazivanje uz razlog, Stripe kartica ili plaćanje na mjestu, historija, recenzije obavljenih tretmana, profil i obavijesti.
- Vlasnik: dashboard, termini, historija klijenata, naplate, sadržaj i tri PDF izvještaja za preuzimanje i štampu.
- Administrator: dodatno korisnici i uloge, referentni gradovi, nazivi statusa i tipovi obavijesti, postavke salona i slanje obavijesti.

Radno vrijeme i avans podešavaju se u postavkama salona. Cijena, valuta i procenat avansa snimaju se uz rezervaciju. Server provjerava radno vrijeme, trajanje i preklapanje u transakciji; konkurentni zahtjevi ne mogu rezervisati isti termin. Završavanje je dozvoljeno tek nakon kraja tretmana i evidentira naplatu na mjestu/preostali iznos. Nova imena statusa vezana su za četiri poslovna stanja; poslovna pravila ostaju definisana na serveru.

## Obavijesti

Promjena rezervacije/plaćanja upisuje `NotificationOutbox` u istu bazu. API objavljuje poruku uz potvrdu brokera. Odvojeni worker upisuje stvarnu obavijest, koristi ID događaja protiv duplikata i preusmjerava trajno neuspjele poruke u `.dead` red nakon ponovnih pokušaja. Aplikacija automatski osvježava obavijesti i omogućava označavanje pročitanih. Klik na obavijest otvara puni tekst u dijalogu, uključujući već pročitane poruke. Zatvaranje dijaloga označava nepročitanu poruku pročitanom. Dugme „Označi sve kao pročitano“ obuhvata sve poruke trenutnog korisnika, nezavisno od filtera, i osvježava listu i brojač. Profil omogućava isključivanje obavijesti. Email servis se ne koristi, prema odabranoj funkcionalnosti obavijesti u aplikaciji.

## Lozinka i sesija

Registracija izdaje jednokratni kod za oporavak koji korisnik treba sačuvati. Kod važi godinu dana. Ekran za zaboravljenu lozinku traži korisničko ime/email, kod i novu lozinku. Uspješan reset poništava kod i stare JWT sesije te izdaje novi kod. Novi kod se može dobiti i iz prijavljenog profila. Odjava poništava JWT na serveru; odgovor 401 vraća aplikaciju na prijavu. Lozinke koriste bcrypt.

Pregled objavljenog sadržaja i aktivnih referentnih lista dostupan je gostima. Rezervacije, profil, historija plaćanja, personalizovane preporuke, obavijesti i administracija zahtijevaju važeći JWT i odgovarajuću ulogu. Kontakt forma dostupna je i gostima, uz validaciju i ograničenje pet slanja u minuti po IP adresi. Odjava ili istek sesije vraćaju korisnika na gostujući pregled. Health, Stripe povrat i potpisani webhook ostaju tehnički javne rute.

Galerija podržava zaseban opis slike do 3000 znakova, uređivanje naslova/opisa/kategorije i deaktivaciju. Opis se prikazuje u detalju slike i ulazi u pretragu. Migracija `GalleryDescriptions` dodaje polje postojećoj bazi bez brisanja slika; postojeći opisi su početno prazni i mogu se unijeti kroz panel sadržaja.

## Stripe sandbox

U `backend/.env` postaviti `STRIPE_SECRET_KEY=sk_test_...` i `STRIPE_WEBHOOK_SECRET=whsec_...`. Živi ključevi se odbijaju. Podaci kartice unose se na Stripe Checkout stranici; API ih ne prima. Za demonstraciju koristiti test karticu `4242 4242 4242 4242`, budući datum isteka i bilo koji trocifreni CVC. Ponovljeni zahtjev vraća postojeći otvoreni Checkout. Plaćanje se potvrđuje serverom kod Stripea i može automatski potvrditi rezervaciju. Otkazivanje plaćene rezervacije traži stvarni Stripe test refund.

Za lokalnu dostavu stvarnih webhook događaja koristiti Stripe CLI: `stripe listen --forward-to localhost:5000/api/stripe/webhook`, postaviti njegov signing secret u `.env` i ponovo pokrenuti API. Provjeriti putanju u `StripeWebhookController` ako se konfiguracija mijenja. Povrat iz Checkouta otvara `beautystudio://payment-return`; aplikacija tada ponovo provjerava status na serveru. Ručno osvježavanje je također dostupno. Kod fizičkog telefona treba izgraditi aplikaciju s LAN adresom računara i postaviti odgovarajući `PAYMENT_MOBILE_RETURN_BASE_URL`.

## Izgradnja i provjera

```powershell
flutter pub get
flutter analyze --no-pub
flutter test
dotnet build backend/BeautyStudio.sln
python -X utf8 test/fresh_install_test.py --demo
flutter build apk --release --dart-define=API_BASE_URL=http://10.0.2.2:5000
flutter build windows --release --dart-define=API_BASE_URL=http://localhost:5000
```

Za provjeru nove instalacije može se pokrenuti `python -X utf8 test/fresh_install_test.py --demo`. Skripta koristi privremenu bazu i red na portu 5001.

APK izlaz je `build/app/outputs/flutter-apk/app-release.apk`. Windows zahtijeva cijeli `build/windows/x64/runner/Release` folder, uključujući DLL-ove i `data`, a ne samo EXE. APK koristi razvojni potpis za lokalnu seminarsku demonstraciju.

## Predaja

Dokumentacija sistema preporuke: `recommender-dokumentacija.md`.

Build ZIP (`fit-build-GGGG-MM-DD.zip`) sadrži APK i kompletan Windows `Release` folder i postavlja se isključivo kao prilog GitHub Release-a. U release se ne postavlja `.env`; u repozitoriju se nalazi samo šifrovana arhiva `backend/.env-tajne.zip`, a šifra se dostavlja kroz DLWMS.

Build ZIP se lokalno priprema skriptom `./scripts/prepare-release.ps1 -ReleaseDate GGGG-MM-DD`.
