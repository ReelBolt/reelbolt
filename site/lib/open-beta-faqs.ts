import { HOME_FAQS, PRICING_FAQS, type Faq } from './faqs.ts';

/**
 * The English source of the FAQ answers the free open beta changes. `messages/en/_open-beta/faq.json`
 * and `messages/en/openBeta.json` carry the same text for the pages, entry for entry. No answer carries a figure: every limit on the page is
 * read from the catalog row.
 */
export const OPEN_BETA_HOME_FAQ_ANSWERS: Record<number, string> = {
  2: 'Most videos start from footage you already shot, which ReelBolt edits into a finished cut. Software teams can also start from their product’s code, with no footage at all. Generated video can add clips and b-roll you never shot. ReelBolt does not make a video from a text prompt alone or from photos alone.',
  5: 'A reviewer agent scores every draft against the brief before you see it, and drafts that fall short go back through production. With editing rooms, several AI editors and a director also weigh the big decisions before the cut is made.',
  6: 'On the hosted service, your projects, footage and finished videos stay in your workspace, and the AI services only receive what a job needs. You bring your own AI provider keys and choose which model each agent uses. The code is open source, so you can also run the whole platform on your own infrastructure.',
  8: 'Yes. A shot director plans short clips such as cutaways, a cold open or an end card, and they are generated under a spending cap you set, with your own AI provider keys. Your provider bills you for the generation, and the estimate shows the most a run can use before you start.',
  12: 'It is built for short videos, about a minute and a half or less. It does not make long presenter videos or image carousels, and it cannot yet re-cut a finished video into another shape. Several different shots make a real edit, while one long take can only be trimmed. ReelBolt is a free open beta, so expect rough edges.',
};

export const OPEN_BETA_PRICING_FAQS: Faq[] = [
  {
    question: 'Is ReelBolt free?',
    answer:
      'Yes. ReelBolt is a free open beta. It is non-commercial and open source, there is nothing to buy, and you do not enter a card.',
  },
  {
    question: 'What do I need to bring?',
    answer:
      'Your own AI provider keys. You connect your account with the provider you choose, pick which model each agent uses, and the provider bills you directly for what you use.',
  },
  {
    question: 'How do I know what a run will use before it starts?',
    answer:
      'Before every run you see an estimate in credits: about how much it will use, and usually a range from a low to a high figure. Generated video is shown as an “up to” amount. The estimate is a guide to the size of a run. ReelBolt does not charge for it.',
  },
  {
    question: 'What are the limits?',
    answer:
      'The beta limits export resolution, storage and how many runs go at once. They are listed on this page.',
  },
  {
    question: 'Are there plans, promo codes or refunds?',
    answer:
      'No. There is one free offer, so there are no plans to choose between, no promo codes and nothing to refund.',
  },
  {
    question: 'Can I render on my own computer?',
    answer:
      'Not yet. The self-serve download for pairing a Windows or Linux machine with your workspace has not been released.',
  },
  {
    question: 'Is my footage used to train AI models?',
    answer:
      'No. We do not train models on your content, and we do not sell it. With your own provider keys, the prompts and media a job needs go to the provider you chose, under that provider’s terms. You can also run it yourself: the code is open source.',
  },
  {
    question: 'Can I run ReelBolt myself?',
    answer:
      'Yes. The code is open source under AGPL-3.0, and the repository is linked on this page.',
  },
];

export function homeFaqs(openBeta: boolean): Faq[] {
  if (!openBeta) return HOME_FAQS;
  return HOME_FAQS.map((faq, index) => ({ question: faq.question, answer: OPEN_BETA_HOME_FAQ_ANSWERS[index] ?? faq.answer }));
}

export function pricingFaqs(openBeta: boolean): Faq[] {
  return openBeta ? OPEN_BETA_PRICING_FAQS : PRICING_FAQS;
}
