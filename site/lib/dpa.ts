// The Data Processing Agreement (DPA, GDPR Article 28) published as Section 15 of the Privacy Policy
// and, in its Italian translation, at /legal/dpa-it. ONE source of truth for both languages: the
// clauses, the sub-processor appendix and the security appendix are rendered by
// components/legal/DpaDocument.tsx, so the two languages cannot drift in structure (dpa.test.ts).
//
// Accepted together with the Terms (Terms Section 10): the Terms and Privacy versions move together
// and a full acceptance records both rows. Do not add a separate checkbox anywhere.
//
// The English text prevails; the Italian is a translation provided for convenience. Clauses are numbered 15.1-15.11 and the
// appendices A and B; the sub-processor and measure rows are the same in both languages.

import { OPEN_BETA, OPEN_BETA_LEGAL_DATE, OPEN_BETA_LEGAL_DATE_IT, OPEN_BETA_LEGAL_VERSION } from './legal-placeholders.ts';

/** Same value as the legal_documents Privacy version this text ships with. Only the label on the DPA page reads it: no acceptance, seeder or migration does. */
export const DPA_VERSION = OPEN_BETA ? OPEN_BETA_LEGAL_VERSION : '2026-11-30';
export const DPA_EFFECTIVE_DATE = OPEN_BETA ? OPEN_BETA_LEGAL_DATE : 'November 30th, 2026';
export const DPA_EFFECTIVE_DATE_IT = OPEN_BETA ? OPEN_BETA_LEGAL_DATE_IT : '30 novembre 2026';

export type DpaLanguage = 'en' | 'it';

export interface DpaClause {
  id: string;
  title: string;
  text: string;
}

export interface DpaSubprocessor {
  name: string;
  activity: string;
  location: string;
}

export interface DpaTexts {
  heading: string;
  versionLabel: string;
  intro: string;
  clauses: DpaClause[];
  appendixAHeading: string;
  appendixAColumns: [string, string, string];
  subprocessors: DpaSubprocessor[];
  appendixBHeading: string;
  measures: string[];
}

// Appendix A rows shared by both languages: names never change.
const SCC_EN = 'Also outside the EEA, under Standard Contractual Clauses';
const SCC_IT = 'Anche fuori dallo SEE, con Clausole contrattuali tipo';

export const DPA_EN: DpaTexts = {
  heading: 'Data Processing Agreement (DPA)',
  versionLabel: `Version ${DPA_VERSION}, effective ${DPA_EFFECTIVE_DATE}`,
  intro:
    'This agreement under Article 28 of Regulation (EU) 2016/679 (GDPR) is between you, the customer and ' +
    'controller (the "Client"), and the operator of ReelBolt named in Section 1, the processor (the ' +
    '"Provider"). The Client is the account holder; if you use the Service on behalf of an organisation or ' +
    'workspace, the Client is that organisation. If you accept on behalf of an organisation or workspace, you ' +
    'confirm that you have the authority to accept for it, and this agreement then binds that organisation. ' +
    'It applies to every Client, and it is part of the Terms of Service: you accept it by accepting the ' +
    'Terms. The English version prevails; the Italian version is a translation provided for convenience.',
  clauses: [
    {
      id: '15.1',
      title: 'Roles',
      text:
        'The Client is the controller of the personal data contained in the content it uploads and generates ' +
        'with ReelBolt and in the data of its own users. The Provider processes it as processor, only to ' +
        'provide the service.',
    },
    {
      id: '15.2',
      title: 'Subject matter, nature and purpose',
      text:
        'The processing serves to provide ReelBolt: uploading and storing content, processing with artificial ' +
        'intelligence models, editing, generating and exporting video, and technical support.',
    },
    {
      id: '15.3',
      title: 'Data and data subjects',
      text:
        "Data of the Client's users (name, email, access and usage data, technical logs) and data contained in " +
        'the uploaded material (images, video, voices, text), which may concern people filmed or mentioned. ' +
        'The Client does not upload special categories of data (Article 9 GDPR) unless necessary and under its ' +
        'own responsibility. If it uses avatars or synthetic voices of real people, the Client warrants that ' +
        'it has their consent.',
    },
    {
      id: '15.4',
      title: 'Duration',
      text: "The processing lasts as long as the Client's subscription. When it ends, clause 15.9 applies.",
    },
    {
      id: '15.5',
      title: "Provider's obligations",
      text:
        'The Provider: (a) processes the data only on the Client\'s documented instructions, being the Terms ' +
        'of Service, this agreement and the settings chosen in the service, and informs the Client if it ' +
        'believes an instruction is contrary to the law; (b) has the data processed only by persons bound by ' +
        'confidentiality; (c) adopts the security measures in Appendix B; (d) does not use the Client\'s ' +
        'content for purposes other than providing the service, except as stated for individual ' +
        'sub-processors in Appendix A.',
    },
    {
      id: '15.6',
      title: 'Sub-processors',
      text:
        'The Client gives general authorisation to the sub-processors listed in Appendix A. The Provider ' +
        'announces changes to the list at least 30 days in advance, by updating its privacy notice; the ' +
        'Client may object on data-protection grounds and, if no solution is found, cancel the subscription. ' +
        'The Provider imposes obligations on sub-processors equivalent to those of this agreement.',
    },
    {
      id: '15.7',
      title: 'Transfers outside the EEA',
      text:
        'If a sub-processor processes data outside the European Economic Area, the transfer takes place on ' +
        'the basis of an adequacy decision or the European Commission Standard Contractual Clauses.',
    },
    {
      id: '15.8',
      title: 'Assistance to the Client',
      text:
        'The Provider assists the Client in answering requests from data subjects, in data protection impact ' +
        'assessments and in prior consultation, where needed. It tells the Client of any personal data ' +
        'breach without undue delay and in any case within 48 hours of becoming aware of it, with the ' +
        'information available.',
    },
    {
      id: '15.9',
      title: 'Deletion and return',
      text:
        "When the subscription ends, the Client may download its content for the plan's retention period; " +
        'after that the Provider deletes it, unless the law requires otherwise. On written request, the ' +
        'Provider confirms that deletion has taken place.',
    },
    {
      id: '15.10',
      title: 'Audits',
      text:
        'The Provider makes available to the Client the information needed to show compliance with this ' +
        'agreement. The Client may ask for an audit, at most once a year and with 30 days\' notice, at its ' +
        'own cost and respecting the confidentiality of other customers.',
    },
    {
      id: '15.11',
      title: 'AI providers chosen by the Client',
      text:
        "If the Client connects its own account with an AI provider, the data sent to that provider is " +
        'processed under the direct agreement between the Client and that provider, which is not a ' +
        "sub-processor of the Provider. Automatic safety checks still use the providers chosen by the Provider.",
    },
  ],
  appendixAHeading: 'Appendix A: Sub-processors',
  appendixAColumns: ['Sub-processor', 'Activity', 'Place of processing'],
  subprocessors: [
    { name: 'Hetzner Online GmbH', activity: 'Hosting of the service servers, cloud workers and access logs', location: 'Germany (Falkenstein and Nuremberg)' },
    { name: 'Cloudflare, Inc. (R2)', activity: 'Storage of uploaded and generated content, and of the files of the nightly reporting export; the encrypted nightly database backup, kept 30 days', location: SCC_EN },
    { name: 'Cloudflare, Inc. (email)', activity: 'Sending of service emails', location: SCC_EN },
    { name: 'Cloudflare, Inc. (website and app traffic)', activity: 'Proxy and protection of website and app traffic: requests and responses pass through Cloudflare in transit, including your IP address and browser details', location: SCC_EN },
    { name: 'Microsoft (Power BI)', activity: 'Internal reporting: a nightly export of account and usage data, held as files in Cloudflare R2, is read by Power BI', location: SCC_EN },
    { name: 'Grafana Labs (Grafana Cloud)', activity: 'Telemetry, error reports and monitoring of the service', location: 'European Union' },
    { name: 'Anthropic, Google (Gemini), DeepSeek', activity: 'Language models used during workflows', location: SCC_EN },
    { name: 'OpenAI and Azure OpenAI', activity: 'Models used during workflows and automatic safety checks; transcription of the audio of a video or audio file the Client asks to transcribe, and word timing of generated voice-over lines, when OpenAI or Azure OpenAI is the workspace\'s transcription provider: the whole audio track goes in WAV chunks, with a language hint when one is set, without the picture; a voice-over line goes whole. On a self-hosted voice server, the recording given for a cloned voice also goes there, as uploaded and with its file name', location: SCC_EN },
    { name: 'fal.ai', activity: 'Subject detection, depth, image generation and editing; video generation from a first frame or a prompt; video generation from reference pictures, talking-avatar video and lip-sync, video upscale, frame interpolation and extending a video past its border; audio cleanup, music and sound effects; transcription, when fal.ai serves ElevenLabs\' speech-to-text model as the workspace\'s transcription provider: the whole audio track of a video or audio file the Client asks to transcribe, in WAV chunks with a language hint when one is set and without the picture, and each generated voice-over line, whole, to time its words', location: SCC_EN },
    { name: 'Google (Nano Banana, Veo), Alibaba (Wan), Kuaishou (Kling), Shengshu (Vidu), ElevenLabs (through fal.ai)', activity: 'Model makers that run, for fal.ai, the models used for picture editing, scene pictures and pictures with avatars (Google Nano Banana, the default picture-edit model), video from reference pictures (Alibaba Wan by default, Google Veo when selected), video from a first frame or a prompt (Shengshu Vidu and Kuaishou Kling by default, or the model the workspace selects), talking-avatar video (Kling, when the workspace administrator selects it) and audio cleanup, music and sound effects (ElevenLabs); your content reaches them through fal.ai. Models that fal.ai runs itself, such as the one that cuts an object out of a video, do not reach their maker', location: SCC_EN },
    {
      name: 'Black Forest Labs (FLUX)',
      activity:
        'Image generation and editing. Under its own terms it may use inputs and outputs to train its models',
      location: SCC_EN,
    },
    { name: 'MiniMax', activity: 'Image generation and editing and other models used in workflows, including lip-sync through fal.ai', location: SCC_EN },
    { name: 'Higgsfield', activity: 'Video generation, only when the workspace administrator selects a Higgsfield model: the prompt and a starting picture', location: SCC_EN },
    { name: 'Fish Audio', activity: 'Speech synthesis, including with a voice cloned from a recording supplied by the Client; and transcription, when Fish Audio is the workspace\'s transcription provider: the whole audio track of a video or audio file the Client asks to transcribe, in WAV chunks with a language hint when one is set and without the picture, and each generated voice-over line, whole, to time its words', location: SCC_EN },
    { name: 'ipinfo.io', activity: 'IP address check at sign-up, to prevent abuse', location: SCC_EN },
  ],
  appendixBHeading: 'Appendix B: Security measures',
  measures: [
    'Access to production systems is restricted to the Provider, with personal credentials.',
    "Logical separation of each Client's data within the service.",
    'Servers hosted in data centres in the European Union, with a daily database backup.',
    'Communications between users and the service are encrypted over HTTPS.',
    'Access logs kept for 30 days; monitoring of errors and incidents, with notification of breaches (clause 15.8).',
  ],
};

export const DPA_IT: DpaTexts = {
  heading: 'Accordo sul trattamento dei dati personali (DPA)',
  versionLabel: `Versione ${DPA_VERSION}, in vigore dal ${DPA_EFFECTIVE_DATE_IT}`,
  intro:
    "Accordo ai sensi dell'art. 28 del Regolamento (UE) 2016/679 (GDPR) tra te, cliente e titolare del " +
    'trattamento (il "Cliente"), e il gestore di ReelBolt indicato nella Sezione 1, responsabile del ' +
    'trattamento (il "Fornitore"). Il Cliente è il titolare dell\'account; se usi il servizio per conto di ' +
    "un'organizzazione o di uno spazio di lavoro, il Cliente è quell'organizzazione. Se accetti per conto di " +
    "un'organizzazione o di uno spazio di lavoro, confermi di avere l'autorità di accettare per essa e questo " +
    "accordo vincola poi quell'organizzazione. Si applica a ogni Cliente e fa parte dei Termini di servizio: lo " +
    "accetti accettando i Termini. Prevale la versione inglese; la versione italiana è una traduzione fornita per comodità.",
  clauses: [
    { id: '15.1', title: 'Ruoli', text: 'Il Cliente è titolare dei dati personali contenuti nei contenuti che carica e genera con ReelBolt e nei dati dei propri utenti. Il Fornitore li tratta come responsabile, solo per erogare il servizio.' },
    { id: '15.2', title: 'Oggetto, natura e finalità', text: 'Il trattamento serve a erogare ReelBolt: caricamento e archiviazione dei contenuti, elaborazione con modelli di intelligenza artificiale, montaggio, generazione ed esportazione di video, assistenza tecnica.' },
    { id: '15.3', title: 'Dati e interessati', text: "Dati degli utenti del Cliente (nome, e-mail, dati di accesso e di utilizzo, log tecnici) e dati contenuti nei materiali caricati (immagini, video, voci, testi), che possono riguardare persone riprese o citate. Il Cliente non carica categorie particolari di dati (art. 9 GDPR) se non necessario e sotto la propria responsabilità. Se usa avatar o voci sintetiche di persone reali, il Cliente garantisce di averne il consenso." },
    { id: '15.4', title: 'Durata', text: "Il trattamento dura quanto l'Abbonamento del Cliente. Alla cessazione si applica il punto 15.9." },
    { id: '15.5', title: 'Obblighi del Fornitore', text: "Il Fornitore: (a) tratta i dati solo su istruzione documentata del Cliente, costituita dai Termini di servizio, da questo accordo e dalle impostazioni scelte nel servizio, e lo informa se ritiene un'istruzione contraria alla legge; (b) fa trattare i dati solo a persone tenute alla riservatezza; (c) adotta le misure di sicurezza dell'Appendice B; (d) non usa i contenuti del Cliente per finalità diverse dall'erogazione del servizio, salvo quanto indicato per i singoli sub-responsabili nell'Appendice A." },
    { id: '15.6', title: 'Sub-responsabili', text: "Il Cliente autorizza in via generale i sub-responsabili elencati nell'Appendice A. Il Fornitore comunica le modifiche all'elenco con almeno 30 giorni di preavviso, aggiornando la propria informativa privacy; il Cliente può opporsi per motivi legati alla protezione dei dati e, se non si trova una soluzione, disdire l'Abbonamento. Il Fornitore impone ai sub-responsabili obblighi equivalenti a quelli di questo accordo." },
    { id: '15.7', title: 'Trasferimenti fuori dallo SEE', text: 'Se un sub-responsabile tratta dati fuori dallo Spazio economico europeo, il trasferimento avviene sulla base di una decisione di adeguatezza o delle Clausole contrattuali tipo della Commissione europea.' },
    { id: '15.8', title: 'Assistenza al Cliente', text: 'Il Fornitore assiste il Cliente nel rispondere alle richieste degli interessati, nella valutazione d\'impatto e nella consultazione preventiva, se necessarie. Comunica al Cliente ogni violazione dei dati personali senza ingiustificato ritardo e comunque entro 48 ore da quando ne ha conoscenza, con le informazioni disponibili.' },
    { id: '15.9', title: 'Cancellazione e restituzione', text: "Alla cessazione dell'Abbonamento il Cliente può scaricare i propri contenuti per il periodo di conservazione del piano; poi il Fornitore li cancella, salvo obblighi di legge. Su richiesta scritta, il Fornitore conferma l'avvenuta cancellazione." },
    { id: '15.10', title: 'Verifiche', text: 'Il Fornitore mette a disposizione del Cliente le informazioni necessarie a dimostrare il rispetto di questo accordo. Il Cliente può chiedere una verifica, al massimo una volta l\'anno e con 30 giorni di preavviso, a proprie spese e nel rispetto della riservatezza degli altri clienti.' },
    { id: '15.11', title: 'Fornitori di AI scelti dal Cliente', text: "Se il Cliente collega un proprio account di un fornitore di AI, i dati inviati a quel fornitore sono trattati in base all'accordo diretto tra il Cliente e quel fornitore, che non è un sub-responsabile del Fornitore. I controlli automatici di sicurezza usano comunque i fornitori scelti dal Fornitore." },
  ],
  appendixAHeading: 'Appendice A – Sub-responsabili',
  appendixAColumns: ['Sub-responsabile', 'Attività', 'Luogo del trattamento'],
  subprocessors: [
    { name: 'Hetzner Online GmbH', activity: 'Hosting dei server del servizio, dei worker cloud e log di accesso', location: 'Germania (Falkenstein e Norimberga)' },
    { name: 'Cloudflare, Inc. (R2)', activity: "Archiviazione dei contenuti caricati e generati e dei file dell'esportazione notturna per i report; il backup notturno cifrato del database, conservato 30 giorni", location: SCC_IT },
    { name: 'Cloudflare, Inc. (e-mail)', activity: 'Invio di e-mail di servizio', location: SCC_IT },
    { name: 'Cloudflare, Inc. (traffico del sito e dell\'app)', activity: "Proxy e protezione del traffico del sito e dell'app: richieste e risposte passano da Cloudflare in transito, compresi il tuo indirizzo IP e i dati del browser", location: SCC_IT },
    { name: 'Microsoft (Power BI)', activity: "Report interni: un'esportazione notturna di dati di account e di utilizzo, conservata come file in Cloudflare R2, è letta da Power BI", location: SCC_IT },
    { name: 'Grafana Labs (Grafana Cloud)', activity: 'Telemetria, segnalazioni di errore e monitoraggio del servizio', location: 'Unione Europea' },
    { name: 'Anthropic, Google (Gemini), DeepSeek', activity: 'Modelli linguistici usati durante i workflow', location: SCC_IT },
    { name: 'OpenAI e Azure OpenAI', activity: "Modelli usati durante i workflow e controlli automatici di sicurezza; trascrizione dell'audio di un video o di un file audio che il Cliente chiede di trascrivere e temporizzazione delle parole delle battute di voce fuori campo generate, quando OpenAI o Azure OpenAI è il fornitore di trascrizione dello spazio di lavoro: l'intera traccia audio va in blocchi WAV, con un'indicazione della lingua quando impostata, senza l'immagine; una battuta di voce fuori campo va intera. Su un server vocale self-hosted vi va anche la registrazione fornita per una voce clonata, così come caricata e con il suo nome di file", location: SCC_IT },
    { name: 'fal.ai', activity: "Riconoscimento dei soggetti, profondità, generazione e modifica di immagini; generazione di video da un primo fotogramma o da un prompt; generazione di video da immagini di riferimento, video con avatar parlante e sincronizzazione labiale, upscale video, interpolazione dei fotogrammi ed estensione di un video oltre il bordo; pulizia dell'audio, musica ed effetti sonori; e trascrizione, quando fal.ai serve il modello di riconoscimento vocale di ElevenLabs come fornitore di trascrizione dello spazio di lavoro: l'intera traccia audio di un video o di un file audio che il Cliente chiede di trascrivere, in blocchi WAV con un'indicazione della lingua quando impostata e senza l'immagine, e ogni battuta di voce fuori campo generata, intera, per temporizzarne le parole", location: SCC_IT },
    { name: 'Google (Nano Banana, Veo), Alibaba (Wan), Kuaishou (Kling), Shengshu (Vidu), ElevenLabs (tramite fal.ai)', activity: "Produttori che eseguono per fal.ai i modelli usati per la modifica delle immagini, le immagini di scena e le immagini con avatar (Google Nano Banana, il modello predefinito di modifica delle immagini), i video da immagini di riferimento (Alibaba Wan come predefinito, Google Veo se selezionato), i video da un primo fotogramma o da un prompt (Shengshu Vidu e Kuaishou Kling come predefiniti, o il modello scelto dallo spazio di lavoro), i video con avatar parlante (Kling, quando l'amministratore dello spazio di lavoro lo seleziona) e la pulizia dell'audio, la musica e gli effetti sonori (ElevenLabs); i tuoi contenuti li raggiungono tramite fal.ai. I modelli che fal.ai esegue direttamente, come quello che ritaglia un oggetto da un video, non raggiungono il loro produttore", location: SCC_IT },
    { name: 'Black Forest Labs (FLUX)', activity: 'Generazione e modifica di immagini. Secondo i propri termini può usare input e output per addestrare i suoi modelli', location: SCC_IT },
    { name: 'MiniMax', activity: 'Generazione e modifica di immagini e altri modelli usati nei workflow, compresa la sincronizzazione labiale tramite fal.ai', location: SCC_IT },
    { name: 'Higgsfield', activity: "Generazione di video, solo quando l'amministratore dello spazio di lavoro seleziona un modello Higgsfield: il prompt e un'immagine di partenza", location: SCC_IT },
    { name: 'Fish Audio', activity: "Sintesi vocale, anche con voce clonata da una registrazione fornita dal Cliente; e trascrizione, quando Fish Audio è il fornitore di trascrizione dello spazio di lavoro: l'intera traccia audio di un video o di un file audio che il Cliente chiede di trascrivere, in blocchi WAV con un'indicazione della lingua quando impostata e senza l'immagine, e ogni battuta di voce fuori campo generata, intera, per temporizzarne le parole", location: SCC_IT },
    { name: 'ipinfo.io', activity: "Verifica dell'indirizzo IP alla registrazione, per prevenire abusi", location: SCC_IT },
  ],
  appendixBHeading: 'Appendice B – Misure di sicurezza',
  measures: [
    'Accesso ai sistemi di produzione riservato al Fornitore, con credenziali personali.',
    'Separazione logica dei dati di ciascun Cliente all\'interno del servizio.',
    'Server ospitati in data center nell\'Unione Europea, con backup giornaliero del database.',
    'Comunicazioni tra utenti e servizio cifrate tramite HTTPS.',
    'Log di accesso conservati per 30 giorni; monitoraggio di errori e incidenti, con notifica delle violazioni (punto 15.8).',
  ],
};

const OPEN_BETA_CLAUSE_TEXT: Record<DpaLanguage, Record<string, string>> = {
  en: {
    '15.4': "The processing lasts as long as the Client has an account. When the account is closed, clause 15.9 applies.",
    '15.6':
      'The Client gives general authorisation to the sub-processors listed in Appendix A. The Provider ' +
      'announces changes to the list at least 30 days in advance, by updating its privacy notice; the ' +
      'Client may object on data-protection grounds and, if no solution is found, stop using the service and ' +
      'delete the account. The Provider imposes obligations on sub-processors equivalent to those of this agreement.',
    '15.9':
      'When the account is closed, the Client may download its content for the retention period stated in the ' +
      'Privacy Policy; after that the Provider deletes it, unless the law requires otherwise. On written request, ' +
      'the Provider confirms that deletion has taken place.',
    '15.11':
      "If the Client connects its own account or key with an AI provider, the key is stored encrypted and the data " +
      'sent to that provider is processed under the direct agreement between the Client and that provider, which ' +
      'is not a sub-processor of the Provider. Automatic safety checks still use the providers chosen by the Provider.',
  },
  it: {
    '15.4': "Il trattamento dura quanto l'account del Cliente. Alla chiusura dell'account si applica il punto 15.9.",
    '15.6':
      "Il Cliente autorizza in via generale i sub-responsabili elencati nell'Appendice A. Il Fornitore comunica le " +
      "modifiche all'elenco con almeno 30 giorni di preavviso, aggiornando la propria informativa privacy; il " +
      "Cliente può opporsi per motivi legati alla protezione dei dati e, se non si trova una soluzione, smettere di " +
      "usare il servizio e cancellare l'account. Il Fornitore impone ai sub-responsabili obblighi equivalenti a quelli di questo accordo.",
    '15.9':
      "Alla chiusura dell'account il Cliente può scaricare i propri contenuti per il periodo di conservazione indicato " +
      "nell'informativa privacy; poi il Fornitore li cancella, salvo obblighi di legge. Su richiesta scritta, il " +
      "Fornitore conferma l'avvenuta cancellazione.",
    '15.11':
      "Se il Cliente collega un proprio account o una propria chiave di un fornitore di AI, la chiave è conservata " +
      "cifrata e i dati inviati a quel fornitore sono trattati in base all'accordo diretto tra il Cliente e quel " +
      "fornitore, che non è un sub-responsabile del Fornitore. I controlli automatici di sicurezza usano comunque i fornitori scelti dal Fornitore.",
  },
};

function forOpenBeta(texts: DpaTexts, lang: DpaLanguage): DpaTexts {
  if (!OPEN_BETA) return texts;
  const replacements = OPEN_BETA_CLAUSE_TEXT[lang];
  return {
    ...texts,
    clauses: texts.clauses.map((clause) =>
      replacements[clause.id] ? { ...clause, text: replacements[clause.id] } : clause,
    ),
  };
}

export const DPA_TEXTS: Record<DpaLanguage, DpaTexts> = {
  en: forOpenBeta(DPA_EN, 'en'),
  it: forOpenBeta(DPA_IT, 'it'),
};

