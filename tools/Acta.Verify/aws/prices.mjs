// Prints what the Acta Verify test stack costs, from AWS's public price list, before anything is started:
// node tools/Acta.Verify/aws/prices.mjs [--region eu-central-1] [--database db.t4g.medium] [--box t3.large] [--hours 8]
// It needs no AWS account and sends nothing but the request for the price files.

import https from 'node:https';
import readline from 'node:readline';
import zlib from 'node:zlib';

const databaseDiskGb = 20;
const boxDiskGb = 30;
const hoursInMonth = 730;

const option = (name, fallback) => {
    const at = process.argv.indexOf(`--${name}`);
    return at < 0 ? fallback : process.argv[at + 1];
};
// A region's usage types carry its prefix in the price files.
const regions = { 'eu-central-1': ['EUC1', 'Frankfurt'], 'eu-north-1': ['EUN1', 'Stockholm'] };
const code = option('region', 'eu-central-1');
if (!regions[code]) throw new Error(`No prefix known for ${code}: add it to regions in this file.`);
const region = { code, prefix: regions[code][0], name: regions[code][1] };
const database = option('database', 'db.t4g.medium');
const box = option('box', 't3.large');
const hours = Number(option('hours', 8));

// Each price is one on-demand row of a service's file: its usage type, and what tells it from its neighbours.
const postgres = row => row['Database Engine'] === 'PostgreSQL';
const wanted = {
    database: ['AmazonRDS', `InstanceUsage:${database}`, row => postgres(row) && row['Deployment Option'] === 'Single-AZ'],
    databaseDisk: ['AmazonRDS', 'RDS:GP3-Storage', row => postgres(row) && row['Deployment Option'] === 'Single-AZ'],
    databaseCredits: ['AmazonRDS', `CPUCredits:${database.split('.').slice(0, 2).join('.')}`, postgres],
    box: ['AmazonEC2', `BoxUsage:${box}`, row => row['Operating System'] === 'Linux' && row['Pre Installed S/W'] === 'NA' && row.Tenancy === 'Shared' && row.CapacityStatus === 'Used'],
    boxDisk: ['AmazonEC2', 'EBS:VolumeUsage.gp3', () => true],
    boxCredits: ['AmazonEC2', `CPUCredits:${box.split('.')[0]}`, row => row['Operating System'] === 'Linux'],
    address: ['AmazonVPC', 'PublicIPv4:InUseAddress', () => true],
};

// A cell is quoted, with "" for a quote inside it, or empty.
const cells = line => [...line.matchAll(/("(?:[^"]|"")*"|[^,]*)(?:,|$)/g)].map(match => (match[1].startsWith('"') ? match[1].slice(1, -1).replaceAll('""', '"') : match[1]));

// Streams one service's file and returns its publication date and the rows of the usage types wanted from it.
function read(service) {
    const usages = Object.values(wanted).filter(([from]) => from === service).map(([, usage]) => `"${region.prefix}-${usage}"`);
    const url = `https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/${service}/current/${region.code}/index.csv`;
    return new Promise((resolve, reject) => {
        https
            .get(url, { headers: { 'Accept-Encoding': 'gzip' } }, response => {
                if (response.statusCode !== 200) {
                    reject(new Error(`${url} answered ${response.statusCode}.`));
                    return;
                }
                const body = response.headers['content-encoding'] === 'gzip' ? response.pipe(zlib.createGunzip()) : response;
                let header = null;
                let published = '';
                const rows = [];
                readline
                    .createInterface({ input: body })
                    .on('line', line => {
                        if (header === null) {
                            const start = cells(line);
                            if (start[0] === 'Publication Date') published = start[1].slice(0, 10);
                            if (start[0] === 'SKU') header = start;
                        } else if (usages.some(usage => line.includes(usage))) {
                            const values = cells(line);
                            rows.push(Object.fromEntries(header.map((name, index) => [name, values[index]])));
                        }
                    })
                    .on('close', () => resolve({ published, rows }));
            })
            .on('error', reject);
    });
}

const files = Object.fromEntries(await Promise.all(['AmazonRDS', 'AmazonEC2', 'AmazonVPC'].map(async service => [service, await read(service)])));

// The price of one wanted row; `optional` answers 0 when a size has no such price, as a size without CPU credits.
function price(name, optional = false) {
    const [service, usage, tells] = wanted[name];
    const found = files[service].rows.filter(row => row.TermType === 'OnDemand' && row.usageType === `${region.prefix}-${usage}` && tells(row));
    if (found.length === 0 && optional) return { usd: 0, vcpu: 0 };
    if (found.length !== 1) throw new Error(`Expected one price for ${usage} in ${service}, found ${found.length}: a size AWS does not sell in ${region.name}, or a price list that changed its shape.`);
    return { usd: Number(found[0].PricePerUnit), vcpu: Number(found[0].vCPU) };
}

const lines = [
    [`database ${database}`, price('database').usd],
    [`database disk, ${databaseDiskGb} GB`, (price('databaseDisk').usd * databaseDiskGb) / hoursInMonth],
    [`box ${box}`, price('box').usd],
    [`box disk, ${boxDiskGb} GB`, (price('boxDisk').usd * boxDiskGb) / hoursInMonth],
    ['public address', price('address').usd],
];
const perHour = lines.reduce((sum, [, usd]) => sum + usd, 0);
const flatOut = hours * (price('database').vcpu * price('databaseCredits', true).usd + price('box').vcpu * price('boxCredits', true).usd);

console.log(`AWS price list for ${region.name} (${region.code}), published ${files.AmazonRDS.published}, USD, before tax.\n`);
for (const [name, usd] of lines) console.log(`  ${name.padEnd(28)}${usd.toFixed(4)} per hour`);
console.log(`  ${'together'.padEnd(28)}${perHour.toFixed(4)} per hour\n`);
console.log(`  ${`${hours} hours`.padEnd(28)}${(perHour * hours).toFixed(2)}`);
console.log(`  ${'at most, for CPU credits'.padEnd(28)}+${flatOut.toFixed(2)}  (every vCPU flat out for all ${hours} hours)`);
console.log(`  ${'a month, were it forgotten'.padEnd(28)}${(perHour * hoursInMonth).toFixed(0)}  (the stack's timer deletes the database and the box after its hours)`);
console.log('\nThe password secret, the timer, the bucket and the log cost cents or nothing.');
