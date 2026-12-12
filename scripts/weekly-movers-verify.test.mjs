import test from 'node:test';
import assert from 'node:assert/strict';
import {weekBounds} from './weekly-movers-query.mjs';
import {orderedMoveBruteForce} from './weekly-movers-verify.mjs';
test('week is IST calendar Monday-Friday even for a weekend cutoff',()=>{assert.deepEqual(weekBounds('2026-12-11'),{from:'2026-12-07',to:'2026-12-11'});assert.deepEqual(weekBounds('2026-12-12'),{from:'2026-12-07',to:'2026-12-11'});assert.deepEqual(weekBounds('2026-12-08'),{from:'2026-12-07',to:'2026-12-08'});assert.throws(()=>weekBounds('2026-02-30'));});
test('global high before global low cannot become an ordered rise',()=>{const result=orderedMoveBruteForce([{date:'2026-12-07',low:100,high:200},{date:'2026-12-08',low:50,high:80},{date:'2026-12-09',low:55,high:60}]);assert.equal(result.min_date,'2026-12-08');assert.equal(result.max_date,'2026-12-09');assert.ok(Math.abs(result.move_pct-20)<1e-8);});
test('one candle does not imply an intraday ordered move',()=>{assert.equal(orderedMoveBruteForce([{date:'2026-12-07',low:1,high:1000}]),null);});
test('equal extrema use earliest high and earliest eligible low',()=>{const result=orderedMoveBruteForce([{date:'2026-12-07',low:100,high:101},{date:'2026-12-08',low:100,high:110},{date:'2026-12-09',low:100,high:110}]);assert.equal(result.min_date,'2026-12-07');assert.equal(result.max_date,'2026-12-08');});
