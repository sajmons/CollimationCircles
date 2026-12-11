# Načrt arhitekture in implementacije podpore astronomskim napravam

## Namen aplikacije

Glavni namen aplikacije je kolimacija teleskopa s pomočjo napredne analize in vizualizacije. Upravljanje naprav je podpora temu poteku, da uporabnik ne potrebuje dodatne programske opreme: napravo usmeri na svetlo zvezdo, s fokuserjem izbere in/out focus, zajame sliko ter sproži analizo, ki poda vizualna navodila za nastavitev vijakov.

Potek, ki ga mora arhitektura podpirati:

1. Izbira oziroma zajem svetle zvezde.
2. Usmerjanje teleskopa, kadar je na voljo montaža.
3. Ostrenje ali razostritev s fokuserjem, kadar je na voljo.
4. Zajem in prikaz slike.
5. Ročna ali napredna analiza kolimacije.
6. Prikaz priporočil za vijake primarnega ogledala in drugih optičnih elementov.

Osnovna analiza in ročno delo z overlayi morata ostati uporabna tudi brez povezane montaže ali fokuserja.

## Sprejete usmeritve

- Nova zasnova naj izhaja iz zahtev aplikacije, ne iz omejitev obstoječih vmesnikov. Obstoječo kodo in vmesnike obdržimo samo, če ustrezajo; neustrezne dele lahko nadomestimo.
- Prenova je postopna, da se ohrani preverjeno vedenje in uporabnikovo delo, vendar ni zahteve, da se ohrani slaba notranja struktura.
- Prvi novi protokol je **INDI**.
- Arhitektura mora podpirati več sočasnih povezav/strežnikov in naprave iz različnih virov. Uporabniški vmesnik lahko večpovezljivost doda postopno.
- Pri menjavi izbrane naprave se prejšnja naprava odklopi. Menjava se ne sme prikazati kot uspešna, če odklopa ni mogoče potrditi.
- Za **N.I.N.A.** je cilj podpora slikam in upravljanju naprav, v obsegu, ki ga omogoča preverjena različica API-ja/vtičnika. Preveriti je treba tudi lastništvo naprav, avtentikacijo in varnost.
- **INDIGO** je predviden kot samostojen ponudnik/adapter. Morebitna uporaba njegovega Alpaca agenta ne nadomesti načrta za neposredno podporo INDIGO.
- Ohraniti je treba platforme aplikacije (Avalonia/.NET 10), MVVM, DI, lokalizacijo, teme in obstoječi uporabniški potek.

## Obvezno ohraniti: overlayi, plasti in profili

Overlaji, plasti in `CollimationHelper` so osrednje orodje za ročno analizo in vizualizacijo povezav med stanjem teleskopa, vijaki, optično cevjo in zaponkami primarnega ogledala. Lahko so tudi vhodni podatki analize.

Pred posegi je treba popisati in ohraniti:

- vrste helperjev, njihove lastnosti, omejitve, vidnost, urejanje, vrstni red in risanje;
- transformacije slike in overlayev (merilo, zasuk, odmik), koordinatni sistem in poravnavo;
- povezavo geometrije vijakov z izračunom navodil ter kalibracijo vijakov;
- ročno analizo in vizualizacijo neodvisno od protokola vira slike;
- serializacijo in združljivost obstoječih profilov.

Če se model helperjev ali profilov spremeni, je potrebna eksplicitna različica formata in migracija starih profilov. Starih podatkov ne zavržemo in jih ne interpretiramo tiho drugače.

Analiza naj prejema sliko in relevantne podatke overlayev prek jasnega, protokolarno neodvisnega modela vhodnih podatkov. Ne sme biti odvisna od konkretnega Alpaca/INDI/N.I.N.A. odjemalca ali kontrol UI.

## Ciljna arhitektura

```text
Avalonia Views
	  ↓ MVVM bindings/commands
ViewModels
	  ↓
Aplikacijske storitve in primeri uporabe kolimacije
	  ↓
Pogodbe za ponudnike, povezave in zmožnosti naprav
	  ↑
Adapterji: Alpaca | INDI | INDIGO | N.I.N.A. | zajem zaslona
```

### View

- Samo prikaz, vezave, teme in lokalizirani nizi.
- Brez HTTP/XML/protokolarne logike in brez neposrednega odjemanja naprav.

### ViewModel

- Stanje prikaza in uporabniški ukazi prek CommunityToolkit.Mvvm.
- Odvisnosti prejme prek konstruktorja/DI.
- Ne ustvarja konkretnih protokolarnih odjemalcev in ne sestavlja protokolarnih zahtev.

### Aplikacijske storitve

- Koordinirajo izbor, življenjski cikel, povezovanje/odklapljanje, analizo, zajem in stanje UI.
- Ločijo izbiro naprave od fizičnega stanja naprave, a upoštevajo sprejeto politiko odklopa ob menjavi.
- Uporabljajo eksplicitne rezultate, preklic, časovne omejitve in obravnavo napak.

### Pogodbe naprav in ponudnikov

Pogodbe naj bodo majhne in razdeljene po funkcijah; ne ustvarjamo enega velikega vmesnika za vse naprave. Pred dokončno določitvijo jih preverimo vsaj proti Alpaci in INDI.

- **Ponudnik**: `IDeviceProvider` odpre povezavo za svojo `ConnectionIdentity`; `DeviceProviderRegistry` izbere ponudnika po natančnem `ProviderId`, zavrne podvojene ID-je in preveri identiteto odprte povezave. Dodajanje ponudnika ne zahteva protokolarne vejitve v registru ali ViewModelu.
- **Povezava**: `IDeviceProviderConnection` zagotavlja skupni tok `IDeviceDiscoveryFeed` in asinhrono sprostitev. `ConnectionId` je stabilen, neprozoren ID konfiguracije, ki jo razume ponudnik; Alpaca naslov, INDI strežnik ali lokalni vir ostanejo v ponudniku, ne v skupnem modelu.
- **Funkcije naprave**: `IDeviceFeatureAdapter<TFeature>` in `IDeviceFeatureRegistry<TFeature>` ločeno ustvarjata tipizirane pogodbe za posamezno funkcijo na napravi znotaj njene aktivne povezave. `DeviceFeature<TFeature>` ohrani identiteto naprave, register pa zavrne napačno vezavo; odsotna funkcija je `false`/`null`, ne lažna implementacija. Nov protokol registrira adapterje samo za podprte funkcije.
- **Identiteta naprave**: ponudnik + identiteta povezave/strežnika + ID naprave pri viru. Ime ali številka sama ne zadoščata.
- **Vir slike**: začetek/ustavitev, sličice, napredek, lastništvo virov in podprte nastavitve.
- **Montaža**: premikanje, varna ustavitev ter zmožnosti sledenja/parkiranja.
- **Fokuser**: premik, ustavitev, položaj, enote/omejitve in podprte funkcije.
- **Zmožnosti**: izrecno opisujejo, kaj posamezna naprava dejansko podpira. UI ne sklepa o podpori iz imena protokola.

Zajem zaslona je vir slike, ne fizična kamera. Lahko uporablja isti nadaljnji slikovni/analizni potek, ne da bi navidezno implementiral funkcije kamere.

Povezava in operativno stanje sta različna podatka. Povezava mora podpirati vsaj stanje connected/disconnected/unknown; ločeno se poroča zasedenost, napaka in zmožnosti. Potrditev zahteve za odklop ni dokaz fizičnega odklopa.

Enote morajo biti jasne. Npr. `MoveAxis` hitrost in `PulseGuide` trajanje pulza niso ista semantika; korak fokuserja ni univerzalna fizična razdalja.

### DI in sestava aplikacije

- Registracija adapterjev in storitev v DI composition rootu.
- Konkretne implementacije so skrite za pogodbami.
- ViewModeli ne uporabljajo globalnega service locatorja za nove odvisnosti; obstoječo rabo se zmanjšuje postopoma, ne z nepovezanim množičnim prepisom.
- Ponudniki naj se lahko dodajo brez sprememb jedra analize in brez protokolarnih vejitev po ViewModelih.

## Faze implementacije

### Faza 0 — Popis in varovalni testi

1. Popisati dejanski potek od vira slike do prikaza, ročne analize in napredne analize.
2. Popisati vse tipe `CollimationHelper`, transformacije, kalibracijo vijakov, profile in formate serializacije.
3. Popisati življenjski cikel naprav, odkrivanje, menjavo, napake, preklic in stanje povezave.
4. Vzpostaviti persistentni testni projekt in ga pravilno vključiti v obstoječi solution/entry point.
5. Dodati teste za kritično vedenje:
   - hiter klik, držanje, spust ter preklic zagona gibanja teleskopa;
   - ustavitev ob izgubi fokusa/pointer capture ali povezave;
   - menjavo naprave in neuspešno/nepotrjeno odklapljanje;
   - menjavo vira slike in preprečevanje uporabe zastarele sličice;
   - nalaganje/shranjevanje starih profilov in konkretnih helperjev;
   - geometrijo overlayev, transformacije ter povezavo vijakov z navodili;
   - pot analize od slike/parametrov do rezultatov.

**Merilo zaključka:** kritično vedenje je ponovljivo v testih brez prave astronomske opreme; stari profili se pravilno naložijo.

#### Faza 0 — popis in regresijska zaščita

- **Pot slike in menjava vira:** Alpaca in zajem zaslona pošiljata sličice z generacijo zajema; `CameraService` ob menjavi ali ustavitvi zavrne stare sličice, prikaz in analiza pa generacijo preverita tudi pri objavi na UI niti. Sporočila nosijo `Mat`, ki ostane last pošiljatelja; prejemnik, ki ga zadrži, ga klonira.
- **Plasti in profili:** `SettingsViewModel.Items` vsebuje urejene plasti (krožnice, vijaki, primarni sponki, pajek, Bahtinov maska); profili uporabljajo polimorfno JSON serializacijo, uvoz pa podpira polji `Shapes` in `items`. Regresijski testi pokrivajo zgodovinski `appstate.json` in anonimiziran uporabnikov primer z obema različicama polj.
- **Vijaki in analiza:** analiza uporablja prvi `ScrewViewModel` za število in zasuk vijakov, `ScrewCalibrationViewModel` pa kalibracijo. Headless testi pokrivajo geometrijo vseh petih helperjev, transformacije in pot sintetične slike do rezultata in navodil za vijake.
- **Naprave in povezava:** `StreamViewModel.DeviceSelection` uveljavlja ekskluzivno napravo v skupini in preveri odklop pred menjavo. `DiscoveredDevice.ConnectionStatus` razlikuje connected/disconnected/unknown ter ločeno vodi napako in zasedenost. Testi dejanskega preklopa preverjajo tudi nepotrjen odklop.
- **Premik montaže:** headless gumbi in ViewModel ukazi preverjajo pritisk, spust, preklic zagona ter izgubo fokusa, zajema kazalca ali povezave. Alpaca pred gibanjem prebere `Slewing` in stanje pulznega vodenja; če mirovanje ni dokazano, gibanja ne začne in ne pošlje `AbortSlew`. Odjemalec sledi potencialno premaknjenim osem, pri nepotrjeni ustavitvi ohrani stanje možnega gibanja in opozori uporabnika, upošteva `AxisRates` posameznih osi ter ob neimplementiranem `MoveAxis` uporabi rezervni način. Preklic v teku ne zagotavlja, da že sprejeti ukaz ne bo izveden, zato ViewModel počaka in zahteva ustavitev. Testi uporabljajo simuliran HTTP.
- **Hitrosti Alpaca:** odjemalec upošteva območja `AxisRates` posamezne mehanske osi; pri hitrosti v vrzeli izbere najvišjo nižjo podprto, pod vsemi območji pa najnižjo podprto. Ob neuspelem branju ohrani zahtevano hitrost in območja prebere znova ob naslednjem zagonu. Izbira v UI je statična, dejanska prilagoditev se beleži v dnevnik.
- **Ustavitev vira:** zahteve za zagon in ustavitev se izvedejo po vrsti, preverjanje generacije pa poteka pod istim zaklepom. Nepotrjena ustavitev prepreči nov zagon, omogoča ponovni poskus in opozori uporabnika; uspešna ustavitev se objavi šele po zaključku odklopa.
- **Prenos slike Alpaca:** sinhronega prenosa slike po začetku ni mogoče preklicati, zato zajemna zanka ob preklicu pred odklopom počaka njegov zaključek in vrnjene slike ne uporabi. Pozno objavo prepreči preverjanje generacije. Če gonilnik ne odgovori, se lahko ustavitev in naslednji zagon zadržita.
- **Omejitve dokazov:** testi uporabljajo nadzorovan HTTP, headless risalne ukaze in sintetične slike, ne fizične montaže; potrditev ukaza gonilnika ne dokazuje fizične ustavitve. Uporabnikov primer vsebuje vgrajene profile; dodatne stare izvoze je treba preveriti, ko so na voljo.

**Stanje:** popis in avtomatizirana regresijska zaščita sta izvedena, preverjeni primer vgrajenih starih profilov se pravilno naloži in ohrani pri ponovni serializaciji. Združljivosti vseh zgodovinskih izvoženih profilov brez dejanskih primerkov ni mogoče potrditi.

### Faza 1 — Dogovor o domeni in pogodbah

- Na podlagi popisa in testov določiti modele ponudnika, povezave, identitete, naprav, stanj in zmožnosti.
- Določiti lastništvo in življenjsko dobo slik/sličic ter pravila za preklic, zastarele rezultate in sproščanje virov.
- Določiti vhodni model analize, ki lahko vsebuje sliko in ustrezne podatke overlayev.
- Primerjati pogodbe z Alpaco in INDI, preden jih zamrznemo.

**Merilo zaključka:** pogodbe ne vsebujejo Alpaca HTTP/JSON podrobnosti in zmorejo opisati asinhroni INDI model brez lažnih uspehov. Ponudniška registracija in odpiranje povezave sta tipizirana, identiteta pa ostane neprozorna za skupno jedro; odkrivanje naprav in zmogljivosti poteka prek pogodbe, ne prek protokolarnih vejitev.

#### Faza 1 — začetek: identiteta in opazovano stanje

- `ConnectionIdentity` določa ponudnika in stabilno identiteto konfigurirane povezave; `DeviceIdentity` poleg tega vsebuje identiteto naprave pri viru. ID naprave je neprozoren in razlikuje velike/male črke; adapter mora vanj vključiti vse, kar zagotavlja enoličnost pri viru (npr. pri Alpaci vrsto in številko). Naslov, prikazno ime ali številka sama niso globalna identiteta. ID povezave mora ostati stabilen pri ponovni povezavi, različne konfigurirane povezave pa se ne smejo pomešati.
- `DeviceState` je nespremenljiv posnetek opazovanega stanja povezave, aktivnosti, napake in zmožnosti. Nepoznana zmožnost ni enaka nepodprti; tudi neznana povezava ali aktivnost ni dokaz odklopa oziroma mirovanja. Posnetek ne pomeni potrditve fizičnega stanja in ni rezultat ukaza. `HasError` pomeni prisotnost znane napake, ne dokaza, da naprava brez nje ob prekinitvi deluje pravilno.
- `DeviceCatalog` vodi posnetke za eno povezavo in razlikuje prisotnost naprave od stanja povezave. Seja določa izvor dogodkov: ob izgubi povezave, izginotju ali novi seji ostane identiteta ohranjena, stanje in zmožnosti pa postanejo neznani. Prejšnja znana napaka ostane zabeležena. Pozni dogodki stare seje so zavrnjeni, ne da bi vplivali na novo.
- Adapter mora oddajati popolne posnetke stanja z zaporednimi številkami od 1 dalje za posamezno sejo. Vrzel, dvojnik ali drugačen vrstni red razveljavi vsa opazovanja in sejo; klicatelj mora napako obravnavati in ponovno odkriti naprave v novi seji. Zaključek seje ob izgubi povezave ni odvisen od zaporedne številke. Gre za lokalno pogodbo med adapterjem in katalogom, ne za zahtevo, da protokol nudi številčenje dogodkov.
- Ponudnik lahko celoten seznam in stanja naprav objavi kot en atomaren posnetek, tudi kadar je seznam prazen; katalog vseh sprememb posameznega posnetka ne prikazuje po delih. Preslikava identitete Alpaca v endpoint je veljavna samo za preverjeno aktivno sejo in aktualni posnetek, ne kot trajna rezervacija fizične naprave.
- `IDeviceDiscoveryFeed` dostavlja asinhrone spremembe, `DeviceDiscovery.ObserveAsync` pa jih preverja in posreduje različice posnetkov kataloga. Odjemalec mora tok neprekinjeno brati in ob preklicu izprazniti oziroma sprostiti iterator; adapter mora podpreti preklic. Konec toka, napaka ali sprostitev iteratorja razveljavi stanje te seje, napake pa se posredujejo klicatelju. Po koncu mora odjemalec ponovno prebrati katalog in objaviti neznano stanje; zaključek ne pošlje dodatnega posnetka. Pred zakasnjeno objavo mora uporabiti `TryUseSnapshot`, ki pod zaklepom preveri sejo in zaporedje; njegova akcija mora biti kratka in sinhrona.
- `IDeviceConnectionCommands` in `DeviceDisconnectCoordinator` določata pogodbo za odklop: sprejem zahteve ni potrditev, potreben je svež opažen odklop po zahtevi. Neposlano in zavrnjeno sta dovoljena le ob ustreznem dokazu, negotov izid (tudi preklic po začetku) ostane nepotrjen in klicatelj ne sme nadaljevati menjave kot uspešne. Adapter mora zagotoviti, da se opazovanje nanaša na isto napravo in aktualno sejo ter ni predhodno predpomnjeno. Potrditev je izjava vira, ne dokaz fizičnega odklopa.
- `IMountMotionCommands` in `MountStopCoordinator` določata pogodbo za ročno smerno premikanje: zahteva določa smeri sever/jug in vzhod/zahod ter neprozorno izbiro hitrosti posamezne naprave in seje, ne univerzalne fizične hitrosti. Sprejem zagona ne dokazuje gibanja; delno izveden ali dvoumen zagon je negotov in zahteva ustavitev. Ustavitev zajema obe smerni osi in že poslane pulze, ne pa sledenja, in je potrjena le ob svežem opazovanju ustavitve po sprejeti zahtevi za isto napravo in sejo; sicer je stanje neznano. Preklic med zahtevkom ali opazovanjem pomeni nepotrjen izid, druge izjeme se posredujejo klicatelju. Klicatelj in adapter morata preprečiti pozni učinek starega ali sočasnega zagona po potrditvi ustavitve; koordinator tega ne zagotavlja.
- `MountMotionRateCatalog` je popoln nespremenljiv posnetek izbirnih hitrosti za identiteto naprave in njeno sejo. `Revision` se poveča ob vsaki spremembi ponudbe; neprozoren ID je razlikovalen po velikih/malih črkah in ni fizična enota. `CreateRequest` sprejme samo izbiro iz tega posnetka; adapter mora pred oddajo preveriti sejo, različico in ID ter zastarelo izbiro zavrniti brez premika. Sprememba kataloga ne spreminja že potekajočega premika.
- `IFocuserMotionCommands` in `FocuserHaltCoordinator` sta pogodba fokuserja. Absolutni cilj in relativni premik z izrecno smerjo ter pozitivnim številom korakov sta različna zahtevka; koraki so enote naprave, ne fizična razdalja. Znane meje so vključujoče, neznane ostanejo `null`. Podpora načinu in ustavitvi je izražena v `DeviceState`. Sprejem premika ali ustavitve ne potrjuje zaključka; za potrditev ustavitve je potrebno sveže opažanje mirovanja iste naprave in seje po sprejeti zahtevi, adapter pa mora zagotoviti, da dvoumni starejši premiki pozneje ne učinkujejo. Če tega ne more dokazati, vrne neznano stanje. Pogodba ne določa časovno vodenega premika, odkrivanja meja ali UI.
- `CapturedFrame` združi lastništvo slike, generacijo vira in zaporedno številko sličice; `CameraFrameSource` zajame neodvisno kopijo in jo preda analizi. `CameraService` uporablja `ImageFrameBuffer` kot omejen predpomnilnik zadnje slike in odpre novo sejo ob vsaki spremembi generacije. Zastarele, podvojene in pozne sličice ne zamenjajo novejše. Klicatelj posnetek vedno sprosti, analiza ga samo izposodi za sinhrono obdelavo. Odložena objava preveri generacijo z `TryUseGeneration`. To je most do obstoječe kamere, ne dokončna pogodba toka za nove adapterje.
- `ImageSourceIdentity` loči tok naprave (identiteta naprave in neprozoren ID toka) od lokalnega vira, kot je zajem zaslona (ponudnik in ID vira), brez navidezne kamere. ID-ji razlikujejo velike/male črke. `ImageFrameBuffer` obdrži največ eno kopijo zadnje sličice, vsak zajem dobi neodvisno lastništvo in ga mora sprostiti. Menjava ali konec seje razveljavi odložene objave, ne pa že izposojenih kopij. Zaporedne številke so dodeljene po vrstnem redu zajema znotraj seje; vrzeli so dovoljene, podvojene ali pozne sličice so zavrnjene. `TryUseSession` atomarno preveri aktivno sejo ob kratki sinhroni objavi.
- Obstoječi prikaz toka uporablja skupno omejeno čakalno vrsto za sliko kamere in velikost prosojnega prikaza zajema zaslona. Ob zasedeni UI niti obdrži samo zadnjo čakajočo posodobitev in predvidi največ eno čakajočo nalogo; zamenjane slike sprosti. Menjava vira počisti čakajočo posodobitev, zaprtje pa zavrne nove in sprosti njihove slike. Pred dejanskim prikazom še vedno preveri generacijo vira. To je omejitev UI objav, ne dokaz vrstnega reda zajema ali povezava z `ImageFrameBuffer`.
- `ImageResultPublisher` zagotavlja naraščajoči vrstni red objav za enega odjemalca in en potek analize: starejši ali podvojen rezultat ne more prepisati novejšega. Vsak neodvisni odjemalec potrebuje svoj publisher; ob spremembi nastavitev ali preklicu poteka mora klicatelj starega razveljaviti. Kratka sinhrona akcija ne sme spremeniti seje ali poteka; gnezdenje novejše objave se zavrne. Lastnik mora sprostiti rezultate zavrnjenih objav. Zaščita še ni povezana z obstoječo analizo, ki slike obdeluje zaporedno z lastnimi varali vira, poteka in fokusa.
- `CollimationAnalysisInput` je začetni vhod za obstoječo analizo: vsebuje izposojeni posnetek, način in posnetek strani fokusa; generacija, zaporedna številka in slika izhajajo iz istega posnetka. Klicatelj ostane lastnik slike do konca sinhrone analize. `CollimationAnalysisResult` vrne opis, meritev in morebitno poravnavo overlayev, vezane na generacijo vira, zaporedno številko, način in različico fokusa; objava preveri metapodatke rezultata, preden spremeni UI. Ob spremembi fokusa se stara navodila za zvezdo odstranijo, dokler ni na voljo nov rezultat. Kalibracija in geometrija vijakov se namenoma zajameta ob objavi oziroma ponovnem izračunu, zato spremembe med analizo uporabijo najnovejše nastavitve.
- `ScrewOffsetMeasurement` je nespremenljiva meritev velikosti in kota odmika ter neobveznega odmika v pikslih. Analiza optične cevi vrne tipizirano meritev in `OverlayAlignment`; analiza zvezde za notranjo uporabo vrne `StarWavefront`, obstoječa javna metoda pa še vedno vrača slovar z enakimi ključi. Poravnava poteka znotraj varovala generacije. `ScrewGuidanceCalculator` izračuna navodila iz `ScrewGuidanceInput` (meritev odmika in ločen `ScrewGuidanceContext` z mrtvim območjem, številom in zasukom vijakov ter kopijo kalibracije). ViewModel kontekst zajame iz trenutnih nastavitev na UI niti ob objavi rezultata ali ponovnem izračunu, ne ob zajemu slike. Besedilo ostane lokalizirano, obstoječi algoritmi, meja koraka in stroga meja mrtvega območja so ohranjeni.
- Končana kalibracija je vezana na dejanski objekt plasti, število in zasuk vijakov; menjava ali odstranitev izbrane plasti jo razveljavi tudi pri enakem ID. Meritev v teku se ob preklicu, spremembi izbrane plasti ali geometrije ter spremembi ali ustavitvi analize oziroma spremembi fokusa prekine in ne sme objaviti poznega rezultata. Analiza spremlja spremembe prve plasti vijakov in se ob njeni menjavi od prejšnje odjavi; odstranjene ali neizbrane plasti ne sprožajo ponovnega izračuna. Testi pokrivajo odstranitev, zamenjavo, premik, ponastavitev zbirke in podvojeno referenco. To ne pomeni preverbe na fizični opremi.
- **Primerjava:** [INDI protokol](https://docs.indilib.org/protocol/) naprave in lastnosti odkriva asinhrono, lastnosti pa lahko tudi odstrani; [standardne lastnosti](https://docs.indilib.org/drivers/standard-properties/) določajo npr. ločene smerne ukaze, hitrost, povezavo in BLOB. Za fokuser INDI določa ločena absolutni in relativni položaj, smer, časovni premik in prekinitev; [ASCOM fokuser](https://ascom-standards.org/newdocs/focuser.html) pa uporablja `Move` z absolutnim ciljem ali predznačenim relativnim premikom glede na vrsto naprave. Časovnega premika nova pogodba še ne pokriva. [ASCOM teleskop](https://ascom-standards.org/newdocs/telescope.html) opisuje tudi neblokirajoče operacije in ločeno spremljanje stanja. Zmožnosti zato ni mogoče sklepati iz vrste ponudnika ali zgolj uspešne oddaje ukaza.
- Model naprav, katalog, dostava sprememb, medpomnilnik slik ter pogodbe odklopa, ročnega premikanja in fokuserja so izolirana osnova s testi. Pogodba fokuserja (`IFocuserMotionCommands`, `IFocuserPositionFeature`) ima Alpaca adapterja in je priključena prek `ProviderFocuserControlService`; pogodba ročnega premikanja montaže (`IMountMotionCommands`) ima Alpaca adapter `AlpacaMountMotionFeatureAdapter` in je priključena prek `ProviderTelescopeControlService`. INDI smerna stikala in izbira hitrosti niso enaka Alpacinim mehanskim osem in hitrostim v stopinjah na sekundo; časovno omejeni vodilni pulzi zahtevajo ločeno potrditev konca. Življenjski cikel slik je priključen na obstoječo kamero, vhod in rezultat analize pa nosita identiteto sličice in geometrijo overlayev. Neposredni adapter protokola INDI sledi pozneje in ni enak strežniku `indi_alpaca_server` (ta govori Alpaca).

### Faza 2 — Prenova jedra kolimacije brez izgube funkcij

- Ohraniti oziroma prilagoditi modele in UI za plasti, helperje, urejanje, risanje, profile in vijake.
- Ločiti domenske podatke helperjev/profilov od protokolskih naprav.
- Analizo in kalibracijo povezati prek eksplicitnih vhodnih podatkov in rezultatov.
- Ohraniti trenutne algoritme, dokler primerjalni testi ne dokažejo pravilnosti spremembe.
- Uvesti različico sheme profila in migracije samo, če so potrebne.

Analiza pri pridobivanju sličice, varovani objavi in spremljanju pretakanja uporablja `IAnalysisFrameSource`, ne upravljanja kamere. Obstoječi `CameraFrameSource` je v DI privzeti adapter za `ICameraService` in na UI niti preslika dogodek `StateChanged` v nevtralno stanje vira; ob ustavitvi ali menjavi vira se tekoča analiza prekine. Testi preverjajo tudi analizo in stanje z neodvisnim virom. Globalna sporočila `MatMessage`, `CameraStateMessage` in `CameraCaptureProgressMessage` so odstranjena: seje vira slik poročajo prek notranjega `IImageFrameSink` (`CameraService`), ki zavrne vse, kar ne pripada trenutni generaciji, porabniki (`StreamView`, `StreamViewModel`, `CameraControlsViewModel`, `CameraFrameSource`) pa se naročijo na dogodke `ICameraService` (`StateChanged`, `FrameReceived`, `CaptureProgressChanged`, `PixelSizeReported`). Dogodek `FrameReceived` ostaja sinhron: sličico lasti pošiljatelj, naročnik jo mora klonirati, če jo obdrži. Velikost piksla v `SettingsViewModel` zapiše `StreamViewModel`, ne več seja. Algoritmi, profili in prikaz ostanejo nespremenjeni.

Faktor binninga za pretvorbo velikosti slikovnih pik in mrtvo območje navodil analiza prejme od vira, ne več neposredno iz `StreamViewModel`. Kamerni adapter ohranja dosedanje branje trenutno izbrane kamere in privzeto vrednost 1; faktor še ni metapodatek, atomarno vezan na zajeto sličico.

Zaznavanje krožnic za oba načina analize je premaknjeno iz ViewModela v `ClassicCircleDetector`, brez spremembe pragov ali obdelave. Regresijski testi preverjajo geometrijo sintetičnih krožnic, prazno sliko in nespremenjen vhod; prikaz, opis rezultata in koordinacija analize še ostajajo v ViewModelu.

`OpticalTubeGeometry` iz zaznanih krožnic izračuna odmik in poravnavo brez odvisnosti od UI ali vira slike; ViewModel še vedno skrbi za risanje in lokalizacijo. Izbira največje in najmanjše krožnice ter obstoječe formule so ohranjene.

`StarFrameAnalyzer` brez odvisnosti od UI pripravi sliko in vrne valovno čelo ter krožnice za prikaz; risanje in opis rezultata ostajata v ViewModelu. Primerjalni testi preverjajo obstoječe glajenje in normalizacijo za različni velikosti slike in obe strani fokusa.

**Merilo zaključka:** ročni in napredni analizni potek, vizualizacija, navodila za vijake in stari profili delujejo kot prej.

**Stanje:** faza 2 je zaključena v obsegu avtomatiziranih regresijskih preverjanj. Testi preverjajo živo analizo zvezde in optične cevi iz vira, ki ne implementira kamere, vključno z rezultatom in navodili; pokriti so tudi helperji, transformacije, kalibracija in razpoložljivi primeri starih profilov. Testi uporabljajo sintetične slike in headless prikaz, zato ne dokazujejo delovanja z vsako kamero, vsako fizično optiko ali vsemi zgodovinskimi izvozi profilov. Prikaz in koordinacija ostajata v ViewModelu; to ni ovira za priključevanje novih virov prek obstoječe abstrakcije. Dejanska integracija ponudnikov in samostojnega zajema zaslona ostaja v fazi 3, binning pa še ni atomarno vezan na sličico.

### Faza 3 — Adapter Alpaca in zajema zaslona

- Prestavi obstoječo Alpaca funkcionalnost za nove pogodbe; ne ohranjaj vmesnikov, ki silijo jedro v stare predpostavke.
- Iz ViewModelov odstrani neposredni dostop do Alpaca odjemalcev in protokolskih zahtev.
- Zajem zaslona priključi kot samostojen vir slike, ustvarjen samo na podprtih platformah.
- Ohraniti preverjanje dejanskega stanja povezave, status `unknown`, varno gibanje in mehanizem slik.
- Zagotoviti, da se zadnja sličica ob zamenjavi/ustavitvi ne uporabi pomotoma pri novi analizi.

**Merilo zaključka:** regresijski testi in ročni preveritveni scenariji potrjujejo enako uporabniško vedenje; protokol ni v ViewModelih.

**Stanje:** Alpaca ponudnik in funkcija stanja `IDeviceStatusFeature` sta registrirana v ponudniških registrih. Obstoječi UI še kliče prehodni `IDeviceStatusService` z naslovom, vrsto in številko; njegov adapter zdaj vsako zahtevo usmeri prek registra, identitete povezave in tipizirane funkcije ponudnika. ViewModel ohranja koordinacijo, zaklepanje in obvezno sveže branje po ukazu. To je dejanska integracija za stanje, ne pa še celovita integracija izbire naprav ali trajne ponudniške seje v UI.

Ponudniška povezava podpira tok odkrivanja, posodobitve, odstranitve in neznano stanje ob napakah. Za naprave z Alpaca `UniqueID` identiteta preživi spremembo številke; brez njega označuje naslovljivi endpoint, ne dokazane fizične naprave. Funkcija ne uporabi poznega odgovora, če se preslikava med zahtevo spremeni. Privzeti UI še odkriva naprave po starih poteh prek prehodnih storitev; povezava toka odkrivanja z UI seznami ni izvedena in je naloga faze 4.

Statusna funkcija je vezana na revizijo odkritja, iz katere je bila ustvarjena. Po spremembi preslikave zavrne tako novo zahtevo kot pozni odgovor; preverjanje revizije in oddaja statusnega ukaza potekata pod istim zaklepom. Iz posnetka ustvarjena funkcija mora ustrezati prav temu posnetku in endpointu. Test dveh sočasnih Alpaca povezav preverja, da sprememba prve ne razveljavi ali preusmeri ukazov druge. To ne nadomesti varne vezave slikovnega in gibalnega adapterja ali več povezav v UI.

Ponovno odkrivanje kamere ne izbira več prve naprave ali naprave z enakim imenom. Sprememba številke je dovoljena samo ob enoličnem ujemanju `UniqueID`; brez njega ostane izbran prvotni endpoint. Če identitete kamere z `UniqueID` ni mogoče preveriti, zagon javi obstoječo napako zajema. Ob spremembi številke je povezava neznana do ponovnega branja, pozni statusi in ukazi stare različice endpointa pa ne posodobijo nove.

Če je sprememba povezave po začetku zahteve preklicana pred potrditvijo, ViewModel označi stanje kot neznano in zabeleži napako. Pozatega odgovora po preklicu ne uporabi niti, če storitev preklica ne upošteva takoj; testi pokrivajo preklic med ukazom in med ponovnim branjem.

Fokuserjev potek odkrivanja, izbire, premika in ustavitve uporablja storitev `IFocuserControlService` (`ProviderFocuserControlService`), ki gre prek ponudniških pogodb `IFocuserMotionCommands` in `IFocuserPositionFeature`. Izbira zajame endpoint in njegovo revizijo; ob znani spremembi se ukaz na zamenjavo ne pošlje. Po ukazu halt je potrebno sveže branje mirovanja, dvoumen izid poslanega premika pa ostane blokiran tudi po takem branju, saj se lahko stari ukaz izvede pozneje. Ta blokada trenutno velja za življenjsko dobo adapterja: trajna karantena in varen postopek ponovnega prevzema po ponovnem zagonu še nista izvedena. Seja odkrivanja se drži za vsak strežnik posebej, sprostitev enega strežnika (`ReleaseServerAsync`) pa ne vpliva na drugega.

`AlpacaFocuserMotionFeatureAdapter` je Alpaca izvedba pogodbe `IFocuserMotionCommands`, registrirana v DI in vezana na aktivno ponudniško povezavo in revizijo odkritja. Pred oddajo prebere `absolute`, `maxstep` in `maxincrement` ter zahtevo, ki je nepodprta ali zunaj meja (brez potihem skrajšanega premika), vrne kot `NotSent`; neuspeh pred oddajo je prav tako `NotSent`. Napaka v veljavnem Alpaca odgovoru je `Rejected`, vsak drug neuspeh po oddaji `Indeterminate`. Varnostno stanje je skupno vsem funkcijam iste naprave znotraj povezave: nov premik je zavrnjen, dokler sveže branje `ismoving` ne potrdi mirovanja, dvoumen premik pa onemogoči potrjeno ustavitev in nove premike do konca povezave. Opazovanje po ukazu halt je veljavno samo za zadnji sprejeti halt brez novejšega premika. Za Alpaco velja dogovor, da `Inward` pomeni padajoči položaj; protokol fizične smeri ne določa. Branje položaja in mej opravlja ločena pogodba `IFocuserPositionFeature` (`AlpacaFocuserPositionFeatureAdapter`). `IFocuserControlService` izvaja `ProviderFocuserControlService`, ki prek `DeviceDiscoverySession` drži trajno ponudniško povezavo z ozadnjim odkrivanjem (poizvedbe na strežnik vsakih 5 s, dokler je povezava odprta). Premik zunaj mej ali nad `maxincrement` se zavrne brez pošiljanja (`FocuserMoveRefusedException`), uporabnik pa dobi obvestilo; skrajševanja ni več. `AlpacaFocuserClient` je odstranjen.


Montaža je selitev v dveh korakih. Korak 1 je izveden: odkrivanje, izbira, sledenje, parkiranje, optika in koordinate gredo prek ponudniških pogodb `IMountStateFeature` in `IMountInfoFeature` (`AlpacaMountStateFeatureAdapter`, `AlpacaMountInfoFeatureAdapter`) in `ProviderTelescopeControlService`, ki prek `DeviceDiscoverySession` drži trajno ponudniško povezavo (poizvedbe vsakih 5 s, dokler je povezava odprta). Funkciji javita neuspeh z izjemo, razen lastnosti, ki je naprava ne ponuja (optika, koordinate: `null`); rezultat se zavrže, če se med zahtevo spremeni izbira ali endpoint. Korak 2 je izveden: ročno gibanje (`StartMotion`, `StopMotion`) gre prek `AlpacaMountMotionFeatureAdapter` (`IMountMotionCommands`); `ITelescopeMotionBridge` in `AlpacaTelescopeClient` sta odstranjena. Adapter zavrne začetek, če je montaža parkirana, se premika ali vodi s pulzi, in ne vrača v čakalno vrsto: začetek med drugim začetkom je `NotSent`. Če je pulzno vodenje podprto in sledenje vklopljeno, gibanje poteka s ciklom pulzov (400 ms, trajanje sledi hitrosti), sicer z `MoveAxis`; osi se preslikajo EW=0, NS=1, ob 0x400 se poskusi druga os, hitrost pa se omeji na najvišji podprti razpon. Katalog hitrosti je množilnik 1–800 (×0,00418 °/s), storitev izbere najbližji množilnik. Ustavitev pošlje `abortslew` in hitrost 0 na obeh oseh, počaka konec pulzov in potrdi mirovanje z branjem `slewing` in `ispulseguiding`. Po dvoumnem začetku ali ustavitvi so novi premiki zavrnjeni do ponovne povezave, ustavitev pa ostane mogoča po odklopu, dokler ni potrjena (povezava se obdrži). Neuspešen GET z veljavnim Alpaca telesom napake (npr. INDI: HTTP 400 + 1025) se obravnava kot napaka Alpace; PUT z odgovorom, ki ni 2xx, ostane `Indeterminate`.

Zajem zaslona ima samostojno identiteto `ImageSourceIdentity.LocalSource`, ponudnika in sejo v registru slikovnih virov. Ponudnik se registrira samo na podprtih platformah, podporo pa ponovno preveri tudi pred ustvarjanjem dejanskega zajema. Zagon seje potrebuje generacijo slik, ne objekta kamere. Posamezni ponudnik dovoli le eno odprto sejo; ob neuspeli ustavitvi ostane zasedena do uspešnega ponovnega poskusa. `CameraService` (nekdanja `CameraControlService` je združena vanj) prilagaja obstoječo izbiro v UI, hrani edino sejo vira in pred zagonom vsakega vira ustavi prejšnjega; vir izbere po `Camera.ProviderId` (`alpaca`, `indi`, `screen-capture`) — `APIType` je odstranjen, ponudnik je edini razlikovalnik. Testi z lažnima viroma preverjajo vrstni red, napake ustavljanja in zavračanje poznih sličic ob preklopu v obe smeri. Izbor v UI in zunanji življenjski cikel slike še uporabljata obstoječi model kamere. Alpaca kamera je priključena na register kot slikovni vir `ImageSourceIdentity.DeviceSource` (ponudnik `alpaca`, tok `image`; `AlpacaImageSourceProvider`): `CameraService` iz kamere sestavi identiteto (`AlpacaCameraIdentity.ImageSource`) in odpre sejo prek registra; seja `AlpacaCameraCaptureSession` ob vsakem zagonu sama razreši trenutno številko naprave. Identiteta sledi `UniqueID`; ob neuspešnem zagonu seja ostane odprta, dokler ustavitev ni potrjena, nova seja pa se odpre šele po potrjeni ustavitvi prejšnje. Odkrivanje strežnika izvaja `ProviderCameraDiscovery` prek ponudniškega registra: odpre kratkoživo povezavo in `DeviceDiscoverySession`, prebere prvi posnetek kataloga in vrne kamere (urejene po imenu, z `UniqueID`); trajne seje ne drži. Ob napaki HTTP odgovora strežnika (ne omrežja) še vedno poskusi neposredno preverjanje številk naprav (`AlpacaCameraProbe`), ob omrežni napaki ali preklicu pa javi napako. Povezavo s strežnikom in preklic poteka odkrivanja (en žeton preklica na povezavo) vodi `IAlpacaServerService` (`AlpacaServerService`); Zajemna zanka (ki dejansko uveljavi izbrane vrednosti) zdaj živi v seji ponudnika (`AlpacaCameraCaptureSession`); prehodni `AlpacaCameraClient`, `IAlpacaCameraClient`, `IAlpacaCameraBinder` in ponovno odkrivanje z ponovnim poskusom ob neobstoječi napravi so odstranjeni. Zmožnosti kamere (največji binning, razpon ojačenja, razpon ekspozicije) bere ločena pogodba `ICameraControlsFeature` (`AlpacaCameraControlsFeatureAdapter`, prek HTTP); `AlpacaCameraControlsSource` jo ob zagonu seje prebere na kratkoživi povezavi, seja pa prek `ICameraImageSession` izpostavi končne zmožnosti (`Capabilities`, `DeviceNumber`) in `SetControl`, iz katerih `CameraService` sestavi kontrole. Manjkajoče neobvezne lastnosti dobijo privzete vrednosti (brez ojačenja, če metapodatkov ni), prekinitev in sprememba endpointa pa se javita kot napaka. Če naprava poroča največji binning 1, seja še vedno preveri dejansko podporo s preizkusom. Pogodba še ne vsebuje nastavljanja vrednosti: zahteve gredo prek `SetControl`, uveljavi pa jih zajemna zanka med ekspozicijami.

**Odprto do zaključka faze 3:** zajemna zanka kamere je že v seji ponudnika (`AlpacaCameraCaptureSession`); fokuser, montaža (stanje in ročno gibanje), odkrivanje kamer, zagon/ustavitev slike kamere in branje zmožnosti kamere so že na ponudniških pogodbah; ViewModeli pa ne vsebujejo več protokolskih tipov ponudnika.

### Faza 4 — Več povezav in uporabniški potek

- Podatkovni model omogoča več hkratnih povezav in naprave iz različnih virov.
- Določiti politiko ene aktivne naprave na funkcijo (slika/montaža/fokuser) ter jo jasno prikazati.
- Ob menjavi izbrane naprave odklopiti prejšnjo; če odklopa ni mogoče potrditi, ohraniti pošteno stanje napake/neznano in ne prikazati uspeha.
- UI lahko več povezav uvaja postopoma, vendar model in storitve ne smejo biti vezani na en sam globalni Alpaca strežnik.

**Merilo zaključka:** mešani viri in več strežnikov ne povzročijo napačne identitete, stanja ali izbire naprave.

**Stanje:** register slikovnih virov zna usmeriti lokalne in napravi pripadajoče identitete različnim ponudnikom; zaslonski ponudnik dovoljuje samo eno odprto sejo. `StreamViewModel.DeviceSelection` uveljavlja eno povezano napravo na funkcijo (montaža, kamera, fokuser) čez vse strežnike: ob menjavi odklopi prejšnjo, ob nepotrjenem odklopu pa ohrani stanje neznano/napaka in ne prikaže uspeha. Politika je v UI prikazana z napisom v `DevicesUserControl`. Več strežnikov hkrati je podprtih: nastavitve hranijo seznam Alpaca strežnikov (`DeviceServerSetting`; stara nastavitev naslova in vrat se pri nalaganju prenese v enoelementni seznam), `AlpacaServerUserControl` prikazuje vrstico za vsak strežnik z lastnim gumbom Poveži/Prekini, dodajanjem in odstranjevanjem, podvojen strežnik pa se zavrne z obvestilom. Vsaka odkrita naprava (`DiscoveredDevice`) pozna svoj strežnik (`ServerAddress`, `ServerPort`), zato se naprave z isto številko ali `UniqueID` na različnih strežnikih ne mešajo; ob več povezanih strežnikih seznam naprav prikaže tudi naslov strežnika. Gumb strežnika je vedno omogočen in ima zaščito pred ponovnim vstopom na ravni strežnika; ob prekinitvi se ustavita kamera in gibanje, ki pripadata temu strežniku, odklopijo se njegove naprave, odstranijo se samo njegove naprave in izbire, sprosti pa se njegova ponudniška seja (`ReleaseServerAsync` v `ITelescopeControlService` in `IFocuserControlService`, `DisconnectAsync` v `IAlpacaServerService`; ustavitev kamere pred odklopom izvede `StreamViewModel`). Spremljanje stanja naprav (5 s) in spremljanje koordinat teče za vsak povezan strežnik z lastnim žetonom preklica; `ProviderTelescopeControlService` in `ProviderFocuserControlService` držita eno sejo odkrivanja na strežnik. Odprto: delovanje z dvema dejanskima strežnikoma in strojno opremo ni preverjeno (testi uporabljajo lažne storitve), prikaz v UI pa ni preizkušen z zagnanim izrisom. Fazi 3 in 4 sta zato zaključeni v zgoraj navedenem obsegu.

### Faza 5 — INDI adapter

- Implementirati povezavo, odkrivanje in asinhrone posodobitve stanj/lastnosti.
- Obravnavati naprave/lastnosti, ki se dodajo, spremenijo ali izginejo med delovanjem.
- Preslikati podprte zmožnosti in enote; nepodprtih operacij ne predstavljati kot uspešnih.
- Pred izbiro knjižnice preveriti platformno podporo, vzdrževanje in licenco.
- Testirati s simulatorjem ter dejansko INDI konfiguracijo (npr. StellarMate, če je na voljo).

**Stanje (prvi rez):** izveden je lasten minimalen INDI odjemalec (XML prek TCP, privzeta vrata 7624), zato odločitev o zunanji knjižnici in njeni licenci ni potrebna. `IndiDeviceProvider` (`ProviderId = "indi"`, `ConnectionId` = `indi://gostitelj:vrata/`) odpre `IndiConnection`, ki pošlje `getProperties` in iz `def*`/`set*`/`delProperty` sporočil sproti gradi atomarne posnetke naprav (`DeviceChange.Snapshot`). Vrsta naprave izhaja iz `DRIVER_INTERFACE` (samo eden od bitov telescope/CCD/focuser, sicer `Unknown`), povezava iz stikala `CONNECTION`, dejavnost iz stanja `Busy` lastnosti ekspozicije/premika, napaka iz `Alert`. Zmožnosti so `Supported` šele, ko lastnost obstaja; manjkajoča lastnost je `Unknown`, ne `Unsupported`, ker se lahko pojavi po povezavi. Izguba povezave sproži `IOException` v toku odkrivanja in se ne prikaže kot odklop. `IndiDeviceStatusFeatureAdapter` (`IDeviceStatusFeature`) ustvari funkcijo samo za napravo z lastnostjo `CONNECTION`; `ReadConnectionAsync` pred branjem počaka svež odgovor na `getProperties` (časovna omejitev 5 s), nepodprte ali izginule naprave pa zavrne z `DeviceStatusException`. Testi (`IndiProviderTests`) uporabljajo lažen INDI strežnik prek TCP. Registracija je v `App.axaml.cs`; uporabniški vmesnik: gumb Dodaj v seznamu strežnikov ima spustni meni za vrsto ponudnika (Alpaca ali INDI); nastavitev strežnika hrani ponudnika (`Provider`, brez vrednosti = Alpaca), INDI vrstica je privzeto na vratih 7624, enak strežnik se zavrne samo znotraj istega ponudnika. Povezava z INDI strežnikom gre prek `IIndiServerService`: odpre ponudniško povezavo, počaka prvi posnetek naprav (10 s), jo drži odprto in ob izgubi povezave strežnik prikaže kot odklopljen z obvestilom. Naprave INDI strežnika so v seznamih naprav (montaže, kamere, fokuserji; vrsta izhaja iz `DRIVER_INTERFACE`, naprave z neznano vrsto se ne prikažejo): `IIndiServerService` ob vsaki spremembi posreduje posnetek naprav (brez poizvedovanja), model naprave pa nosi `ProviderId`, zato `IsOnServer` velja samo za Alpaca strežnike, `IsOnIndiServer` pa za INDI. Priklop in odklop posamezne naprave (`SetDeviceConnectionAsync`) pošlje stikalo `CONNECTION` in počaka, da strežnik sporoči zahtevano stanje (20 s); izklop strežnika najprej odklopi priklopljene naprave tega strežnika in jih odstrani iz seznamov. Za INDI naprave veljata enako pravilo ene priklopljene naprave na skupino in odklop ob preklopu. INDI fokuser se ob priklopu izbere kot aktivni in ga upravljajo enake kontrole kot Alpaca fokuser; INDI montaža in kamera sta enako podprti (glej spodaj).

**Stanje (INDI fokuser):** `IndiConnection` zdaj hrani vrednosti števnih in stikalnih lastnosti (`ReadPropertyAsync` pošlje `getProperties` za lastnost in počaka svež odgovor, `SendNumbersAsync` in `SendSwitchesAsync` pošljeta `newNumberVector` in `newSwitchVector`). `IndiFocuserPositionFeatureAdapter` (`IFocuserPositionFeature`) bere `ABS_FOCUS_POSITION` (položaj, najmanjša in največja vrednost) ter največji korak iz `REL_FOCUS_POSITION`; `IndiFocuserMotionFeatureAdapter` (`IFocuserMotionCommands`) izvede absolutni premik, relativni premik (`FOCUS_MOTION` + `REL_FOCUS_POSITION`) ali pri gonilniku samo z absolutnim položajem cilj izračuna iz svežega položaja, zaustavitev pošlje prek `FOCUS_ABORT_MOTION`, stanje gibanja pa izhaja iz stanja `Busy` lastnosti. `IndiFocuserControlService` uporablja ponudniške funkcije odprte INDI povezave (`IIndiServerService.GetConnection`) in enako kot Alpaca storitev zavrne premik izven znanih meja; `RoutedFocuserControlService` je registriran kot `IFocuserControlService` in ukaze usmeri k storitvi ponudnika izbranega fokuserja. Ob izklopu ali izgubi INDI strežnika se premikajoči fokuser najprej ustavi, izbira in položaj se počistita, ob izginotju izbranega fokuserja iz strežnika pa tudi. Testi uporabljajo lažen INDI strežnik z modelom položaja in zasedenosti; z dejansko strojno opremo ni preverjeno. Fokuser, ki ga strežnik že javlja kot priklopljenega, se ob vsakem posnetku naprav samodejno izbere (če je edini priklopljeni fokuser), odklopljen izbrani fokuser pa se odstrani iz izbire.

**Stanje (INDI montaža):** `IndiMountStateFeatureAdapter` (`TELESCOPE_TRACK_STATE`, `TELESCOPE_PARK`), `IndiMountInfoFeatureAdapter` (`TELESCOPE_INFO`: goriščna razdalja in odprtina; `EQUATORIAL_EOD_COORD` ali `EQUATORIAL_COORD`: RA v urah, DEC v stopinjah) in `IndiMountMotionFeatureAdapter` (`TELESCOPE_MOTION_NS`/`TELESCOPE_MOTION_WE`, hitrost se preslika na imenovane elemente `TELESCOPE_SLEW_RATE` po položaju na logaritemski lestvici hitrosti; zaustavitev izklopi obe osi, `TELESCOPE_ABORT_MOTION` samo če osi ni) delujejo samo za naprave vrste telescope. Manjkajoča lastnost sledenja ali parkiranja se bere kot izklopljeno, sprememba pa vrže `DeviceStatusException`; zagon premika brez zahtevane osi je `NotSent`. `IndiTelescopeControlService` je enak delovni tok kot Alpaca storitev (izbira, zagon/zaustavitev s potrditvijo, branje stanja), `RoutedTelescopeControlService` je registriran kot `ITelescopeControlService` in ukaze usmeri k ponudniku izbrane montaže. INDI montaža, ki jo strežnik javlja kot priklopljeno, se samodejno izbere, spremljanje koordinat teče tudi za INDI strežnike, ob izklopu ali izgubi strežnika se premik ustavi, izbira pa počisti. Testi (`IndiMountTests`) uporabljajo lažen INDI strežnik z montažo; z dejansko strojno opremo ni preverjeno.

**Stanje (INDI kamera):** `IndiConnection` zdaj obdeluje `setBLOBVector` (base64, po potrebi zlib za format `.z`; hrani zadnjo sliko vsake naprave), `EnableBlobsAsync` (`enableBLOB` Also/Never) in `ExposeAsync`, ki pošlje `CCD_EXPOSURE`, čaka novo sliko, sporoča preostali čas, ob `Alert` vrže `DeviceStatusException` s sporočilom gonilnika, ob preklicu ali izteku časa pa pošlje `CCD_ABORT_EXPOSURE`. `IndiCameraCaptureSession` (`IImageSourceSession`, `ICameraImageSession`) pri zagonu zahteva priklopljeno kamero z lastnostjo `CCD_EXPOSURE`, iz lastnosti prebere zmogljivosti (ekspozicija, binning, ojačenje), po potrebi vklopi `UPLOAD_CLIENT` in `FORMAT_FITS`, objavi velikost piksla in v zanki objavlja sličice prek `IImageFrameSink`; ustavitev prekine tekočo ekspozicijo takoj in izklopi BLOB. `IndiFitsReader` bere FITS (8, 16, 32 bit, float, double; BZERO za neoznačene vrednosti, obrat vrstic in prilagoditev vzorca `BAYERPAT`), druge oblike (JPEG/PNG) dekodira OpenCV. `IndiImageSourceProvider` je registriran v `App.axaml.cs`, `CameraService` ima skupno mesto seje za Alpaca, INDI in zajem zaslona. Priklopljena INDI kamera se samodejno izbere, ob izklopu ali izgubi strežnika pa se prej ustavi. Testi (`IndiCameraTests`) uporabljajo lažen INDI strežnik s FITS slikami; z dejansko strojno opremo ni preverjeno.

**Stanje (preverjanje na dejanski opremi):** opt-in test `LiveIndiHardwareTests` (`CC_LIVE_INDI=gostitelj:vrata`) je uspešno tekel proti dejanskemu INDI strežniku (EQMod Mount, Gemini EAF, LibCamera imx477): priklop in odklop naprav, fokuser ±25 korakov, montaža (odparkiranje, sledenje, kratek premik, ustavitev, vrnitev stanja) ter zajem sličice kamere. Pri tem je bila odkrita tekma: gonilnik (EQMod) lastnosti `TELESCOPE_*` definira nekaj deset milisekund po tem, ko `CONNECTION` javi priklop, zato je takojšnje branje stanja montaže napačno javilo »ni parkirana, ni sledenja, brez optike«. `IndiServerService.SetDeviceConnectionAsync` po potrjenem priklopu zdaj počaka, da se nabor lastnosti naprave umiri (`IndiConnection.WaitForDefinitionsAsync`, obdobje brez sprememb = `settleDelay` ponudnika, največ `observationTimeout`). Prek Alpaca strežnika `indi_alpaca_server` na isti opremi aplikacijski fokuser in montaža (stanje, koordinate, gibanje) delujeta, a strežnik ne vklopi sledenja, ne posreduje priklopa kamere INDI-ju in po začetku ekspozicije preide v stanje napake brez slike; to velja tudi pri neposrednih Alpaca klicih, torej je omejitev strežnika, ne aplikacije.

**Odprto v fazi 5:** ukaz odklopa prek `IDeviceConnectionCommands` ter preverjanje z INDI simulatorjem (npr. StellarMate).

**Merilo zaključka:** skupni pogodbeni testi in integracijski testi pokrivajo dogovorjen scenarij kolimacije prek INDI.

### Faza 6 — N.I.N.A. adapter

- Preveriti konkretno različico N.I.N.A. in Advanced API/ninaAPI: slike/streaming, montaža, fokuser, statusi, ustavljanje in napake.
- Določiti integracijo za sliko **in** upravljanje naprav, omejeno na potrjene API zmožnosti.
- Razjasniti lastništvo: če N.I.N.A. upravlja fizično napravo, naša aplikacija ne sme brez vednosti uporabnika povzročati konfliktov ali napačno potrditi odklopa.
- Preveriti avtentikacijo, TLS in varno shranjevanje poverilnic.

**Merilo zaključka:** objavljena matrika zmožnosti in integracijski testi za ciljno različico API-ja.

### Faza 7 — INDIGO adapter

- Preveriti podprto verzijo protokola, SDK/knjižnico, licence in platforme.
- Implementirati kot samostojen adapter; skupno kodo z INDI deliti samo, če so semantike dokazano združljive.
- Testirati asinhrone spremembe, več virov in varno prekinitev.
- INDIGO Alpaca agenta je mogoče preveriti kot dodatno konfiguracijo, vendar to ni nadomestilo za neposredno podporo.

**Merilo zaključka:** pogodbena in integracijska preverjanja z INDIGO za dogovorjen nabor naprav.

## Katalog teleskopov in kamer

Neodvisno od faz zgoraj aplikacija pozna posodobljiv katalog teleskopov (odprtina, goriščna razdalja) in kamer (velikost piksla), ki izpolni polja v razdelku Optics (Settings).

- Podatki so v `CollimationCircles\data\telescopes\` in `data\cameras\` (`latest.json` + `telescopes.json` / `cameras.json`) in so vgrajeni v aplikacijo kot začetno stanje.
- `CatalogService` ob vsakem zagonu v ozadju prebere oddaljeni `latest.json` (raw.githubusercontent.com); če je `version` višji od najnovejše lokalne kopije (preneseni ali vgrajeni), prenese podatkovno datoteko, preveri njeno veljavnost in jo atomarno zapiše poleg `appstate.json` (`telescopes.json` + `telescopes.latest.json`, enako za kamere). Ob napaki ali brez povezave ostane obstoječa kopija, v dnevnik se zapiše opozorilo.
- Manifest lahko kaže samo na datoteke na istem gostitelju; po uspešni posodobitvi se prikaže obvestilo.
- Podatke popravimo z urejanjem JSON in povečanjem `version` v `latest.json`. Vnosi v `cameras.json` so označeni `from-memory-not-verified`.
- `SettingsViewModel` izpostavi seznama in izbrana vnosa; izbira napolni `TelescopeApertureMm`, `TelescopeFocalLengthMm` oziroma `CameraPixelSizeUm`, vrednosti, ki jih vnos nima, pa ne prepiše. Iskanje v `AutoCompleteBox` zahteva, da se vse vpisane besede pojavijo v imenu.

## Varnost in robni primeri

- Ukaz za premik se prekliče ob spustu kontrolnika; ukazi se ne nadaljujejo zaradi hitrega klika.
- Stop, izguba povezave in menjava naprave imajo določeno semantiko ter testno pokritost.
- Če ustavitve ali povezave ni mogoče potrditi, se stanje označi kot aktivno/neznano/napaka, ne kot uspešno ustavljeno.
- Analiza je vezana na identiteto in generacijo vira slike, da pozna sličica iz stare kamere ne prepiše novega rezultata.
- Časovne omejitve, preklic, napake protokola in omejitve naprav se sporočajo eksplicitno.
- Ne uvajati samodejnih ali nevarnih premikov brez jasne uporabniške potrditve in zaščitnih omejitev.

## Testna strategija

- Enotski testi domenskih pravil, transformacij overlayev, profilov/migracij, geometrije vijakov in izračunov.
- Testi aplikacijskih storitev z lažnimi ponudniki za menjavo, več povezav, napake, preklic in stanje unknown.
- Skupni pogodbeni testi za vsak adapter, prilagojeni dejanskim zmožnostim naprave.
- Integracijski testi s simulatorji Alpaca/INDI/N.I.N.A./INDIGO, kjer so na voljo.
- Ročni testi na dejanskih napravah in podprtih platformah pred izdajo.
- Testni projekt mora biti registriran v obstoječi rešitvi in preverjen v dejansko uporabljenem Visual Studio/CLI entry pointu.

## Prvi izvedbeni koraki

1. Uporabiti obstoječi testni projekt `CollimationCircles.Tests`, registriran v rešitvi.
2. Dopolniti popis podatkovnih pogodb: helperji, tipi izvedenih helperjev, profili, slike, naprave in stanja.
3. Dopolniti manjkajoče regresijske teste za ohranitev profilov/overlayev in varnost premikanja ter menjave vira slike.
4. Na podlagi teh testov sprejeti ciljne pogodbe za vire slik, montaže, fokusere in ponudnike.
5. Šele nato začeti spreminjati produkcijsko kodo: najprej majhen navpični rez Alpaca vira slike, nato adapter Alpaca za naprave, nato INDI.

## Trenutno opažene točke za preverbo

- `CollimationAnalysisViewModel` pridobiva sličice iz `ICameraService` in bere geometrijo/kalibracijo vijakov iz `SettingsViewModel`.
- `ProfileManagerViewModel` deserializira polimorfne `CollimationHelper` tipe; kompatibilnost JSON-a je pomembna.
- `MainView` risanje uporablja vrstni red helperjev ter globalno merilo, zasuk in odmik.
- Neposredne Alpaca odvisnosti za montažo/fokuser/kamero so v fazah 3 in 4 prenesene na ponudniške pogodbe. `StreamViewModel` ne sme ob zaprtju video okna ustaviti spremljanja strežnika (`OnClosed()` je zato prazen): zaprtje okna ob vsaki ustavitvi kamere je sicer onemogočilo odklop in menjavo kamere.
- `CameraService` hrani zadnjo sličico; preveriti je treba njeno čiščenje oziroma označevanje ob spremembi vira.
- Neizvedena nadaljnja poenotenja (zavestno odložena, ker zahtevajo večji preoblikovalni poseg z velikim obsegom testov): (B2) odstranitev `IDeviceStatusService` in verige `ProviderRoutedDeviceStatusService` → register zmožnosti → adapter (odvisna od B4: `StreamViewModel` še naslavlja naprave z (naslov, vrata, vrsta, številka), preslikavo v identiteto ponudnika pa opravi ravno ta storitev; hkrati je tudi koristen testni šiv); (B3, izvedeno v poenostavljeni obliki) skupni potek premikanja fokuserja in montaže je v `FocuserControlServiceBase` in `MountControlServiceBase`, ki ju razširjajo `Provider*ControlService` in `Indi*ControlService`; `Routed*` ostaja usmerjevalnik, izbira in seje pa ostanejo v razredih ponudnikov (INDI fokuser zdaj prevzema strožja Alpaca pravila: po neuspelem ali nepotrjenem premiku je nov premik zavrnjen do potrjene ustavitve); (B4) enoten potek odkrivanja v `StreamViewModel` (`ToggleServerConnectionCommand` in `ToggleIndiServerConnectionAsync`).
- Priprava testov: `CollimationCircles.Tests\TestViewModel.cs` je edino mesto, ki ve, kako se sestavi `StreamViewModel` (testi ga ne ustvarjajo več neposredno, razen prek javnega konstruktorja z Ioc).
- Konsolidacija testov: s `coverlet.collector` je bila izmerjena pokritost vrstic in pogojev za vsak test nižje ravni posebej; odstranjenih je 76 testnih metod (103 testnih primerov, 591 → 488 uspešnih, 1 preskočen), ki ne prispevajo nobene edinstvene vrstice ali veje (`ProviderFocuserControlServiceTests`, `ProviderTelescopeControlServiceTests`, `AlpacaFocuserMotionFeatureTests`, `AlpacaMountMotionFeatureTests`, `AlpacaDeviceProviderTests`, `AlpacaDeviceStatusServiceTests`, `DeviceStatusViewModelTests`, `FocuserAdapterContractTests`, `ReconcileBackoffTests`). Preostali testi nižje ravni so edini, ki pokrivajo posamezne veje; njihova zamenjava s scenariji na ravni view modela (skupna lažna Alpaca HTTP storitev) ostaja odprta.


To so začetne ugotovitve iz pregleda, ne končne specifikacije. Pred prenovo se potrdi vedenje s kodo, testi in obstoječimi profili.
