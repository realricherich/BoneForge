export interface SavedGlamourerDesign {
  identifier: string;
  name: string;
  tags: string[];
  mods: string[];
  summary: string;
  designJson: string;
}

export const SAVED_GLAMOURER_DESIGNS: SavedGlamourerDesign[] = [
  {
    identifier: 'glam-smallclothes-bibo',
    name: 'Smallclothes · Bibo+ Baseline',
    tags: ['smallclothes', 'bibo+', 'body-mod'],
    mods: ['Bibo+ 2.6+', 'Seamless Smallclothes'],
    summary: 'Midlander F (c0201) · e0000 Smallclothes + Bibo+ skin & contours',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-smallclothes-bibo',
        Name: 'Smallclothes · Bibo+ Baseline',
        Tags: ['smallclothes', 'bibo+'],
        Mods: [
          {Name: 'Bibo+ 2.6+', Enabled: true},
          {Name: 'Seamless Smallclothes', Enabled: true},
        ],
        Equipment: {
          Head: {ItemId: 0, Stain: 0, Apply: true},
          Body: {ItemId: 0, Stain: 0, Apply: true},
          Hands: {ItemId: 0, Stain: 0, Apply: true},
          Legs: {ItemId: 0, Stain: 0, Apply: true},
          Feet: {ItemId: 0, Stain: 0, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 1, Apply: true},
          Clan: {Value: 1, Apply: true},
          Gender: {Value: 1, Apply: true},
          BodyType: {Value: 1, Apply: true},
          SkinColor: {Value: 32, Apply: true},
          HairStyle: {Value: 14, Apply: true},
          HairColor: {Value: 22, Apply: true},
        },
      },
      null,
      2,
    ),
  },
  {
    identifier: 'glam-oracle-darkness',
    name: 'Oracle of Darkness · Sculpted Coat',
    tags: ['shb', 'gaia', 'casual', 'yas'],
    mods: ['YAS Sculpted Rig', 'Edenmorn Coat Edit'],
    summary: 'Midlander F (c0201) · Jet Black Coat + Gloves + Heels',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-oracle-darkness',
        Name: 'Oracle of Darkness · Sculpted Coat',
        Tags: ['shb', 'gaia', 'yas'],
        Mods: [
          {Name: 'YAS Sculpted Rig', Enabled: true},
          {Name: 'Edenmorn Coat Edit', Enabled: true},
        ],
        Equipment: {
          Head: {ItemId: 0, Stain: 0, Apply: true},
          Body: {ItemId: 29973, Stain: 1, Apply: true},
          Hands: {ItemId: 29974, Stain: 1, Apply: true},
          Legs: {ItemId: 29975, Stain: 84, Apply: true},
          Feet: {ItemId: 29976, Stain: 1, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 1, Apply: true},
          Clan: {Value: 1, Apply: true},
          Gender: {Value: 1, Apply: true},
          BodyType: {Value: 1, Apply: true},
          SkinColor: {Value: 18, Apply: true},
          HairStyle: {Value: 28, Apply: true},
          HairColor: {Value: 12, Apply: true},
        },
      },
      null,
      2,
    ),
  },
  {
    identifier: 'glam-seraphic-gown',
    name: 'Seraphic Starlight · Pure White Gown',
    tags: ['ew', 'gown', 'pure-white'],
    mods: ['Gen3 Body Parity', 'Starlight Silk Shader'],
    summary: 'Midlander F (c0201) · Pure White Formal Gown & Crown',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-seraphic-gown',
        Name: 'Seraphic Starlight · Pure White Gown',
        Tags: ['ew', 'gown'],
        Mods: [
          {Name: 'Gen3 Body Parity', Enabled: true},
          {Name: 'Starlight Silk Shader', Enabled: true},
        ],
        Equipment: {
          Head: {ItemId: 24510, Stain: 2, Apply: true},
          Body: {ItemId: 28412, Stain: 2, Apply: true},
          Hands: {ItemId: 28413, Stain: 2, Apply: true},
          Legs: {ItemId: 28414, Stain: 63, Apply: true},
          Feet: {ItemId: 28415, Stain: 2, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 1, Apply: true},
          Clan: {Value: 1, Apply: true},
          Gender: {Value: 1, Apply: true},
          BodyType: {Value: 1, Apply: true},
          SkinColor: {Value: 10, Apply: true},
          HairStyle: {Value: 19, Apply: true},
          HairColor: {Value: 3, Apply: true},
        },
      },
      null,
      2,
    ),
  },
  {
    identifier: 'glam-faire-petite',
    name: 'Il Mheg Casual · Child / Petite Outfit',
    tags: ['petite', 'c0204', 'shb'],
    mods: ['Petite Midlander Bibo Bridge'],
    summary: 'Midlander Child F (c0204) · Cerulean Tunic + Smallclothes Shorts',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-faire-petite',
        Name: 'Il Mheg Casual · Child / Petite Outfit',
        Tags: ['petite', 'c0204', 'shb'],
        Mods: [{Name: 'Petite Midlander Bibo Bridge', Enabled: true}],
        Equipment: {
          Head: {ItemId: 0, Stain: 0, Apply: true},
          Body: {ItemId: 33210, Stain: 46, Apply: true},
          Hands: {ItemId: 0, Stain: 0, Apply: true},
          Legs: {ItemId: 0, Stain: 0, Apply: true},
          Feet: {ItemId: 33214, Stain: 46, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 1, Apply: true},
          Clan: {Value: 1, Apply: true},
          Gender: {Value: 1, Apply: true},
          BodyType: {Value: 4, Apply: true},
          SkinColor: {Value: 24, Apply: true},
          HairStyle: {Value: 8, Apply: true},
          HairColor: {Value: 46, Apply: true},
        },
      },
      null,
      2,
    ),
  },
  {
    identifier: 'glam-crimson-kimono',
    name: 'Hingan Crimson Kimono · Dalamud Red',
    tags: ['sb', 'eastern', 'crimson'],
    mods: ['Bibo+ 2.6+', 'Eastern Silk Flow'],
    summary: 'Au Ra F (c1401) · Dalamud Red Hakama & Gold Trim',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-crimson-kimono',
        Name: 'Hingan Crimson Kimono · Dalamud Red',
        Tags: ['sb', 'eastern'],
        Mods: [
          {Name: 'Bibo+ 2.6+', Enabled: true},
          {Name: 'Eastern Silk Flow', Enabled: true},
        ],
        Equipment: {
          Head: {ItemId: 0, Stain: 0, Apply: true},
          Body: {ItemId: 21501, Stain: 14, Apply: true},
          Hands: {ItemId: 21502, Stain: 14, Apply: true},
          Legs: {ItemId: 21503, Stain: 14, Apply: true},
          Feet: {ItemId: 21504, Stain: 92, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 6, Apply: true},
          Clan: {Value: 11, Apply: true},
          Gender: {Value: 1, Apply: true},
          BodyType: {Value: 1, Apply: true},
          SkinColor: {Value: 20, Apply: true},
          HairStyle: {Value: 31, Apply: true},
          HairColor: {Value: 9, Apply: true},
        },
      },
      null,
      2,
    ),
  },
  {
    identifier: 'glam-vanguard-tbse',
    name: 'Vanguard Commander · TBSE Jacket',
    tags: ['tbse', 'dt', 'jacket'],
    mods: ['TBSE 2.x', 'Alexandrian Combat Rig'],
    summary: 'Midlander M (c0101) · Slate Tactical Jacket + Boots',
    designJson: JSON.stringify(
      {
        FileVersion: 1,
        Identifier: 'glam-vanguard-tbse',
        Name: 'Vanguard Commander · TBSE Jacket',
        Tags: ['tbse', 'dt'],
        Mods: [
          {Name: 'TBSE 2.x', Enabled: true},
          {Name: 'Alexandrian Combat Rig', Enabled: true},
        ],
        Equipment: {
          Head: {ItemId: 0, Stain: 0, Apply: true},
          Body: {ItemId: 41201, Stain: 63, Apply: true},
          Hands: {ItemId: 41202, Stain: 1, Apply: true},
          Legs: {ItemId: 41203, Stain: 63, Apply: true},
          Feet: {ItemId: 41204, Stain: 1, Apply: true},
        },
        Customize: {
          ModelId: 0,
          Race: {Value: 1, Apply: true},
          Clan: {Value: 1, Apply: true},
          Gender: {Value: 0, Apply: true},
          BodyType: {Value: 1, Apply: true},
          SkinColor: {Value: 48, Apply: true},
          HairStyle: {Value: 11, Apply: true},
          HairColor: {Value: 54, Apply: true},
        },
      },
      null,
      2,
    ),
  },
];

export function extractGlamourerModsFromJson(designText: string): string[] {
  try {
    const obj = JSON.parse(designText) as {Mods?: unknown};
    if (!Array.isArray(obj.Mods)) return [];
    const mods: string[] = [];
    for (const item of obj.Mods) {
      if (typeof item === 'string' && item.trim()) {
        mods.push(item.trim());
      } else if (item && typeof item === 'object') {
        const rec = item as {Name?: unknown; Mod?: {Name?: unknown}};
        if (typeof rec.Name === 'string' && rec.Name.trim()) {
          mods.push(rec.Name.trim());
        } else if (rec.Mod && typeof rec.Mod.Name === 'string' && rec.Mod.Name.trim()) {
          mods.push(rec.Mod.Name.trim());
        }
      }
    }
    return mods;
  } catch {
    return [];
  }
}
